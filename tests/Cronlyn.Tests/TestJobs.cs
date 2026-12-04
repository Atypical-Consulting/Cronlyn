// Jobs and fakes shared by Cronlyn.Tests and Cronlyn.Properties (linked there).
using Cronlyn.AI;
using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

[CronlynJob("summarize")]
public sealed class Summarize : LlmJob<Ticket, Receipt>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(Ticket payload) => [new(ChatRole.User, payload.Code)];
}

/// <summary>A chat client that answers each call with the next response and records the options it was called with.</summary>
internal sealed class FakeChatClient(Func<int, ChatResponse> respond) : IChatClient
{
    public List<ChatOptions?> Calls { get; } = [];

    public static ChatResponse Answer(string text, long input, long output)
        => new(new ChatMessage(ChatRole.Assistant, text)) { Usage = new UsageDetails { InputTokenCount = input, OutputTokenCount = output } };

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        lock (Calls)
        {
            Calls.Add(options);
            return Task.FromResult(respond(Calls.Count));
        }
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>Fails its first <see cref="Ticket.Level"/> attempts, with an <see cref="InvalidOperationException"/> or, when the code is "arg", an <see cref="ArgumentException"/>.</summary>
[CronlynJob("flaky")]
public sealed class Flaky : IJob<Ticket>
{
    public Task ExecuteAsync(Ticket payload, JobContext context, CancellationToken cancellationToken) => context.Attempt > payload.Level
        ? Task.CompletedTask
        : throw (payload.Code == "arg" ? new ArgumentException($"attempt {context.Attempt}") : new InvalidOperationException($"attempt {context.Attempt}"));
}

[CronlynJob("hourly")]
public sealed class Hourly : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>A payload that records the migrations applied to it.</summary>
public sealed record Trail(List<string> Path);

/// <summary>Returns its payload, so the migrations it went through can be read from the job's result.</summary>
[CronlynJob("versioned")]
public sealed class Versioned : IJob<Trail, Trail>
{
    public Task<Trail> ExecuteAsync(Trail payload, JobContext context, CancellationToken cancellationToken) => Task.FromResult(payload);

    /// <summary>Registers migrations that each append "from-to" to the path, stores a <see cref="Trail"/> at version <paramref name="stored"/> and runs it.</summary>
    public static async Task<JobExecution> RunAsync(int stored, int current, params (int From, int To)[] migrations)
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddVersionedJob(job =>
        {
            job.PayloadVersion = current;
            foreach (var (from, to) in migrations)
            {
                job.MigratePayload(from, to, payload =>
                {
                    payload["path"]!.AsArray().Add($"{from}-{to}");
                    return payload;
                });
            }
        }));
        var id = JobId.New(host.Clock);
        await host.Storage.EnqueueAsync(new Cronlyn.Storage.NewJob
        {
            Id = id, JobName = "versioned", State = JobState.Enqueued, Payload = """{"path":[]}""", PayloadVersion = stored,
            CreatedAt = host.Clock.GetUtcNow(), DueAt = host.Clock.GetUtcNow(),
        });
        await host.RunUntilDoneAsync();
        return (await host.Storage.GetJobAsync(id))!;
    }
}
