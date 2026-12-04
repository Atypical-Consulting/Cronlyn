using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Cronlyn.Tests;

/// <summary>One Cronlyn node with in-memory storage and a fake clock, driven step by step (no real waits).</summary>
internal sealed class TestHost : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    private TestHost(IHost host, FakeTimeProvider clock)
    {
        Host = host;
        Clock = clock;
    }

    public IHost Host { get; }

    public FakeTimeProvider Clock { get; }

    public IJobScheduler Jobs => Host.Services.GetRequiredService<IJobScheduler>();

    public IJobStorage Storage => Host.Services.GetRequiredService<IJobStorage>();

    private CronlynHostedService Engine => Host.Services.GetRequiredService<CronlynHostedService>();

    /// <param name="configure">Registers the jobs.</param>
    /// <param name="services">Adds or replaces services after Cronlyn's.</param>
    /// <param name="now">The fake clock's start, <see cref="Start"/> by default.</param>
    /// <param name="start">False to start the node later with <see cref="StartNodeAsync"/>: until then nothing claims what the test stores.</param>
    public static async Task<TestHost> StartAsync(Action<CronlynBuilder> configure, Action<IServiceCollection>? services = null, DateTimeOffset? now = null, bool start = true)
    {
        var clock = new FakeTimeProvider(now ?? Start);
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddCronlyn(cronlyn =>
        {
            cronlyn.UseInMemory();
            configure(cronlyn);
        });
        services?.Invoke(builder.Services);
        var testHost = new TestHost(builder.Build(), clock);
        if (start)
        {
            await testHost.StartNodeAsync();
        }

        return testHost;
    }

    /// <summary>Starts the host, and with it the node's background loop.</summary>
    public Task StartNodeAsync() => Host.StartAsync(TestContext.Current.CancellationToken);

    /// <summary>Runs every job that is due, then moves the clock to the next due job and repeats, until nothing is left to run.</summary>
    public async Task RunUntilDoneAsync(int maxClockMoves = 50)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (var i = 0; i <= maxClockMoves; i++)
        {
            await Engine.WaitUntilIdleAsync(null, timeout.Token);
            var waiting = await Storage.QueryJobsAsync(new JobQuery { States = [JobState.Scheduled], Limit = 1000 }, timeout.Token);
            if (i == maxClockMoves || waiting.Items.Select(j => j.DueAt).DefaultIfEmpty().Min() is var next && next == default)
            {
                return;
            }

            if (next > Clock.GetUtcNow())
            {
                Clock.SetUtcNow(next);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync(CancellationToken.None);
        Host.Dispose();
    }
}
