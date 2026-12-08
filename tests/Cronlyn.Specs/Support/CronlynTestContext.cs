using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Cronlyn.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Cronlyn.Specs.Support;

/// <summary>
/// Scenario-scoped state, injected by Reqnroll into every binding class (one instance per scenario, disposed by <see cref="Hooks"/>).
/// Given steps are declarative: they add configuration, and the nodes are built lazily by <see cref="EnsureStartedAsync"/> on the first step that
/// needs them. Shared When steps never move the clock; Then steps that need retries to happen call <see cref="RunPendingAsync"/>.
/// Work packages extend it with their own partial file (Support/CronlynTestContext.&lt;Package&gt;.cs).
/// </summary>
public sealed partial class CronlynTestContext : IAsyncDisposable
{
    public static readonly DateTimeOffset DefaultStart = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    /// <summary>The name used by "a job is enqueued" and "the job runs" when no other job is the subject.</summary>
    public const string DefaultJobName = "test-job";

    private readonly Dictionary<string, List<Action<JobBuilder<JsonObject?>>>> _jobs = [];
    private bool _disposed;

    /// <summary>The clock shared by every node. Replaced (not moved backwards) when a Given sets an earlier time before the nodes start.</summary>
    public TestClock Clock { get; private set; } = new(DefaultStart);

    /// <summary>Behaviours and recorded runs of the test jobs, shared by every node.</summary>
    public TestJobRegistry Runs { get; } = new();

    /// <summary>Applied to every node's <see cref="CronlynBuilder"/>, in order, after the test jobs are registered.</summary>
    public List<Action<CronlynBuilder>> CronlynConfiguration { get; } = [];

    /// <summary>Applied to every node's service collection, after <c>AddCronlyn</c>.</summary>
    public List<Action<IServiceCollection>> ServiceConfiguration { get; } = [];

    /// <summary>Per-node configuration (index, builder): names, roles.</summary>
    public List<Action<int, CronlynBuilder>> NodeConfiguration { get; } = [];

    /// <summary>The storage provider. Null: one <see cref="InMemoryJobStorage"/> shared by every node and kept across restarts.</summary>
    public Action<CronlynBuilder>? Storage { get; set; }

    internal InMemoryJobStorage SharedInMemoryStorage { get; } = new();

    /// <summary>What the nodes use when <see cref="Storage"/> is null: <see cref="SharedInMemoryStorage"/>, pulsing <see cref="Clock"/> after every call.</summary>
    internal IJobStorage ProbedStorage => field ??= StorageProbe.Wrap(SharedInMemoryStorage, () => Clock.Pulse());

    /// <summary>The real time <see cref="WaitUntilIdleAsync"/> waits at most: 30 seconds, more for scenarios that run thousands of jobs.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How many nodes <see cref="EnsureStartedAsync"/> starts.</summary>
    public int NodeCount { get; set; } = 1;

    /// <summary>Registers Cronlyn with <c>AddCronlynClient</c> instead of <c>AddCronlyn</c>.</summary>
    public bool ClientMode { get; set; }

    public List<TestNode> Nodes { get; } = [];

    public bool IsStarted => Nodes.Count > 0;

    /// <summary>The job the scenario talks about ("the job state is ...").</summary>
    public JobId? LastJobId { get; set; }

    /// <summary>The result of the last When step that returns something (an enqueue id, a parse result, an MCP response).</summary>
    public object? LastResult { get; set; }

    /// <summary>The exception of the last When step that is expected to fail.</summary>
    public Exception? LastException { get; set; }

    /// <summary>The attempt count of the job when the shared "is dead-lettered" step left it.</summary>
    public int DeadLetteredAttemptCount { get; set; }

    /// <summary>The audit entry the last operator action must have written (action, target): set by the When step that performed it.</summary>
    public (string Action, string Target)? ExpectedAudit { get; set; }

    /// <summary>Payloads to use when a step enqueues a job by name without one.</summary>
    public Dictionary<string, JsonObject> DefaultPayloads { get; } = [];

    /// <summary>When set (by a Given owned by another package, for example a NativeAOT app), "a job is enqueued" calls it instead.</summary>
    public Func<Task<JobId>>? EnqueueOverride { get; set; }

    /// <summary>When set, "the job state is ..." reads the state from it instead of the first node.</summary>
    public Func<Task<JobState>>? JobStateOverride { get; set; }

    public IReadOnlyCollection<string> RegisteredJobNames => _jobs.Keys;

    /// <summary>Run once, in order, right after the nodes first start: runtime setup a Given declares before any node exists (a recurring job added at runtime).</summary>
    public List<Func<Task>> AfterStart { get; } = [];

    /// <summary>Extra instants where <see cref="AdvanceToAsync"/> stops, for work the engine cannot see coming (the planned end of a run that takes time).</summary>
    public ConcurrentBag<DateTimeOffset> WakeUps { get; } = [];

    public TestNode FirstNode => IsStarted ? Nodes[0] : throw new InvalidOperationException("No node is running. Call EnsureStartedAsync first.");

    public IJobScheduler Scheduler => FirstNode.Scheduler;

    internal IJobStorage JobStorage => FirstNode.Storage;

    /// <summary>Sets the current time. Before the nodes start any time is allowed; afterwards the clock only moves forward (without running the engine).</summary>
    public void SetCurrentTime(DateTimeOffset time)
    {
        if (!IsStarted)
        {
            Clock = new TestClock(time);
        }
        else
        {
            Clock.SetUtcNow(time);
        }
    }

    /// <summary>Registers a test job (a <see cref="TestJob"/> under this name, payload <see cref="JsonObject"/>). Calling it again adds configuration.</summary>
    public void RegisterJob(string name, Action<JobBuilder<JsonObject?>>? configure = null)
    {
        if (!_jobs.TryGetValue(name, out var list))
        {
            if (IsStarted)
            {
                throw new InvalidOperationException($"'{name}' must be registered before the nodes start (in a Given step).");
            }

            _jobs[name] = list = [];
        }
        else if (IsStarted && configure is not null)
        {
            throw new InvalidOperationException($"'{name}' cannot be reconfigured after the nodes started.");
        }

        if (configure is not null)
        {
            list.Add(configure);
        }
    }

    public void EnsureJobRegistered(string name)
    {
        if (!_jobs.ContainsKey(name))
        {
            RegisterJob(name);
        }
    }

    public async Task<TestNode> EnsureStartedAsync()
    {
        if (!IsStarted)
        {
            for (var i = 0; i < NodeCount; i++)
            {
                Nodes.Add(await StartNodeAsync(i));
            }

            foreach (var setup in AfterStart)
            {
                await setup();
            }

            AfterStart.Clear();
        }

        return Nodes[0];
    }

    /// <summary>Builds one more node with the scenario's configuration and starts its host, unless <paramref name="start"/> is false.</summary>
    public async Task<TestNode> StartNodeAsync(int index, bool start = true)
    {
        var name = $"node-{index + 1}";
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging();
        builder.Services.AddSingleton<TimeProvider>(Clock);
        builder.Services.AddSingleton(Runs);
        builder.Services.AddSingleton(new TestNodeInfo(name));

        void Configure(CronlynBuilder cronlyn)
        {
            cronlyn.Node.Name = name;
            if (Storage is null)
            {
                cronlyn.UseInMemory();
            }
            else
            {
                Storage(cronlyn);
            }

            foreach (var (jobName, configure) in _jobs)
            {
                cronlyn.AddJob<TestJob, JsonObject?>(jobName, job => configure.ForEach(c => c(job)));
            }

            CronlynConfiguration.ForEach(c => c(cronlyn));
            NodeConfiguration.ForEach(c => c(index, cronlyn));
        }

        if (ClientMode)
        {
            builder.Services.AddCronlynClient(Configure);
        }
        else
        {
            builder.Services.AddCronlyn(Configure);
        }

        if (Storage is null)
        {
            builder.Services.RemoveAll<IJobStorage>();
            builder.Services.AddSingleton(ProbedStorage);
        }

        ServiceConfiguration.ForEach(c => c(builder.Services));
        global::Cronlyn.Storage.InstrumentedJobStorage.Decorate(builder.Services); // again, over the storage the scenario put in place

        var host = builder.Build();
        if (start)
        {
            await host.StartAsync();
        }

        return new TestNode(name, host);
    }

    /// <summary>Stops every node gracefully and starts them again with the same configuration and storage.</summary>
    public async Task RestartAsync()
    {
        var count = Math.Max(Nodes.Count, NodeCount);
        await StopNodesAsync();
        for (var i = 0; i < count; i++)
        {
            Nodes.Add(await StartNodeAsync(i));
        }
    }

    public async Task StopNodesAsync()
    {
        foreach (var node in Nodes)
        {
            await node.DisposeAsync();
        }

        Nodes.Clear();
    }

    /// <summary>Waits until no job is due or running on any node.</summary>
    /// <remarks>
    /// Runs waiting on the scenario (<see cref="TestRun.BlockOn"/>) do not count as running. With several nodes it passes over them until none
    /// had work, since one node's completions can create work that only another node may run.
    /// </remarks>
    public async Task WaitUntilIdleAsync()
    {
        await EnsureStartedAsync();
        using var timeout = new CancellationTokenSource(IdleTimeout);
        bool again;
        do
        {
            again = false;
            foreach (var node in Nodes)
            {
                again |= await node.Engine.WaitUntilIdleAsync(Runs.IsBlocked, timeout.Token);

                // Alert posts and slow-run checks run in the background: wait for those in flight (a later retry is a wake-up instead).
                while (node.Engine.Alerts.IsBusy)
                {
                    await Task.Delay(5, timeout.Token);
                    again = true;
                }
            }
        }
        while (again && Nodes.Count > 1);
    }

    /// <summary>
    /// Waits for a condition the engine reaches asynchronously, for example after a clock move. Checked again each time the default storage
    /// answers a call or a timer is armed or dropped on <see cref="Clock"/> (see <see cref="TestClock.Pulse"/>), never on a real-time delay.
    /// </summary>
    public Task UntilAsync(Func<Task<bool>> condition, string because) => Clock.UntilAsync(condition, because);

    /// <summary>Enqueues a job by name with its default payload (or <paramref name="payload"/>) and remembers its id.</summary>
    public async Task<JobId> EnqueueAsync(string name, JsonObject? payload = null, EnqueueOptions? options = null)
    {
        EnsureJobRegistered(name);
        await EnsureStartedAsync();
        payload ??= DefaultPayloads.GetValueOrDefault(name);
        JsonElement? json = payload is null ? null : JsonSerializer.SerializeToElement(payload);
        var id = await Scheduler.EnqueueAsync(name, json, options);
        LastJobId = id;
        return id;
    }

    /// <summary>The most recent job of this name in storage, if any.</summary>
    public async Task<JobExecution?> FindLatestJobAsync(string name)
    {
        // Before the nodes start, the jobs a step stored are in the storage the nodes will share.
        var storage = IsStarted ? JobStorage : SharedInMemoryStorage;
        var page = await storage.QueryJobsAsync(new JobQuery { JobName = name, Limit = 1 });
        return page.Items is [var first, ..] ? first : null;
    }

    /// <summary>Moves the clock forward to <paramref name="target"/>, stopping at every due job and recurring occurrence on the way and waiting for idle at each stop.</summary>
    public async Task AdvanceToAsync(DateTimeOffset target)
    {
        await EnsureStartedAsync();
        await WaitUntilIdleAsync();
        while (Clock.GetUtcNow() < target)
        {
            var next = await NextWakeUpAsync();
            Clock.SetUtcNow(next is { } n && n < target ? n : target);
            await WaitUntilIdleAsync();
        }
    }

    public Task AdvanceAsync(TimeSpan by) => AdvanceToAsync(Clock.GetUtcNow() + by);

    /// <summary>Moves the clock through every scheduled job (retries, delays), but not recurring occurrences, until none is left or <paramref name="max"/> has elapsed.</summary>
    public async Task RunPendingAsync(TimeSpan? max = null)
    {
        await EnsureStartedAsync();
        var limit = Clock.GetUtcNow() + (max ?? TimeSpan.FromDays(1));
        await WaitUntilIdleAsync();
        while (await NextScheduledJobAsync() is { } due && due <= limit)
        {
            if (due > Clock.GetUtcNow())
            {
                Clock.SetUtcNow(due);
            }

            await WaitUntilIdleAsync();
        }
    }

    /// <summary>
    /// The next instant the engine has work: a scheduled job, a recurring job's stored due time, a pending occurrence a crashed node left
    /// (taken over after <see cref="Cronlyn.Engine.RecurringEngine.StaleAfter"/>), or a <see cref="WakeUps"/> entry. Read from storage, so a
    /// preview (which asks holiday providers) never runs behind the scenario's back.
    /// </summary>
    private async Task<DateTimeOffset?> NextWakeUpAsync()
    {
        var now = Clock.GetUtcNow();
        var candidates = new List<DateTimeOffset>(WakeUps);
        if (await NextScheduledJobAsync() is { } scheduled)
        {
            candidates.Add(scheduled);
        }

        foreach (var recurring in await JobStorage.GetAllRecurringJobsAsync())
        {
            if (recurring is { IsPaused: false, NextDueAt: { } due })
            {
                candidates.Add(due);
            }

            if (recurring.PendingSince is { } since)
            {
                candidates.Add(since + Cronlyn.Engine.RecurringEngine.StaleAfter);
            }
        }

        foreach (var node in Nodes)
        {
            foreach (var due in new[] { node.Engine.Alerts.Sender.NextRetryAt, await node.Engine.Alerts.NextDueAsync(node.Storage, now, CancellationToken.None) })
            {
                if (due is { } d)
                {
                    candidates.Add(d);
                }
            }
        }

        return candidates.Where(c => c > now).Order().FirstOrDefault() is var next && next > now ? next : null;
    }

    private async Task<DateTimeOffset?> NextScheduledJobAsync()
    {
        var page = await JobStorage.QueryJobsAsync(new JobQuery { States = [JobState.Scheduled], Limit = 1000 });
        return page.Items.Count == 0 ? null : page.Items.Min(j => j.DueAt);
    }

    /// <summary>The value of the last When step, or the exception it threw.</summary>
    public T ResultAs<T>() => LastException is not null
        ? throw new InvalidOperationException("The When step threw instead of returning a result.", LastException)
        : LastResult is T result ? result : throw new InvalidOperationException($"The last result is {LastResult?.GetType().Name ?? "null"}, not {typeof(T).Name}.");

    public static DateTimeOffset ParseTime(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    public static TimeSpan ParseDuration(int amount, string unit) => unit switch
    {
        "second" => TimeSpan.FromSeconds(amount),
        "minute" => TimeSpan.FromMinutes(amount),
        "hour" => TimeSpan.FromHours(amount),
        "day" => TimeSpan.FromDays(amount),
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, null),
    };

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Runs.EndScenario();
        await StopNodesAsync();
    }
}

/// <summary>One Cronlyn host. <see cref="Scheduler"/> and <see cref="Storage"/> come from one long-lived scope.</summary>
public sealed class TestNode(string name, IHost host) : IAsyncDisposable
{
    private readonly AsyncServiceScope _scope = host.Services.CreateAsyncScope();

    public string Name { get; } = name;
    public IHost Host { get; } = host;
    public IServiceProvider Services => _scope.ServiceProvider;
    public IJobScheduler Scheduler => Services.GetRequiredService<IJobScheduler>();
    internal IJobStorage Storage => Services.GetRequiredService<IJobStorage>();

    /// <summary>The node's engine (internal): idle waits that ignore blocked test runs, shutdown state.</summary>
    internal global::Cronlyn.Engine.CronlynHostedService Engine => Host.Services.GetRequiredService<global::Cronlyn.Engine.CronlynHostedService>();

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        try
        {
            await Host.StopAsync();
        }
        finally
        {
            Host.Dispose();
        }
    }
}

public sealed record TestNodeInfo(string Name);
