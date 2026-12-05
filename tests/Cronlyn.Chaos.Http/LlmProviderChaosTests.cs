using System.Collections.Concurrent;
using System.Text.Json;
using Cronlyn.AI;
using Cronlyn.Storage;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Chaos.Http;

/// <summary>
/// HTTP chaos on the LLM provider path: real Cronlyn hosts (real clock, in-memory storage) run LLM jobs with the real OpenAI SDK against
/// fake hosts <c>*.llm.test</c> that Dev Proxy answers (devproxy/mocks.json) or breaks (devproxy/devproxyrc.json, devproxy/errors.json).
/// Each test uses its own host, so Dev Proxy's log tells exactly what that test's provider saw.
/// </summary>
[Trait("Category", "slow")]
[Trait("Category", "devproxy")]
public sealed class LlmProviderChaosTests(DevProxy proxy)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_429_with_Retry_After_reschedules_after_that_delay_holds_the_chat_client_and_consumes_no_retry()
    {
        DevProxy.SkipUnlessInstalled();
        await using var app = await App.StartAsync(
            services => services.AddKeyedChatClient("primary", proxy.ChatClient("retry-after.llm.test")),
            cronlyn =>
            {
                cronlyn.AddAI(ai => ai.AddModel("default", chatClientKey: "primary"));
                cronlyn.AddSummarizeTicketJob(job => job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1))); // no retry at all
            });

        var first = await app.EnqueueAsync<SummarizeTicket>(new Ticket("Please refund order 42."));
        await app.EventuallyAsync(async () => (await app.AttemptsAsync(first)).Any(a => a.Outcome == AttemptOutcome.Throttled), "the first job to be throttled");
        var second = await app.EnqueueAsync<SummarizeTicket>(new Ticket("Please refund order 43."));

        (await app.FinishedAsync(first)).State.ShouldBe(JobState.Succeeded);
        (await app.FinishedAsync(second)).State.ShouldBe(JobState.Succeeded);

        var attempts = await app.AttemptsAsync(first);
        attempts.Select(a => a.Outcome).ShouldBe([AttemptOutcome.Throttled, AttemptOutcome.Succeeded]);
        attempts[0].CountsTowardRetries.ShouldBeFalse();
        // The second job was held back without calling the provider while the chat client was on hold.
        (await app.AttemptsAsync(second)).Select(a => a.Outcome).ShouldBe([AttemptOutcome.Throttled, AttemptOutcome.Succeeded]);

        var requests = Requests(await proxy.EventsAsync("retry-after.llm.test", 3));
        requests.Count.ShouldBe(3);
        (requests[1].Timestamp - requests[0].Timestamp).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(2));
        (requests[2].Timestamp - requests[0].Timestamp).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task A_429_with_Retry_After_0_waits_1_second_instead_of_calling_again_at_once()
    {
        DevProxy.SkipUnlessInstalled();
        await using var app = await App.StartAsync(
            services => services.AddKeyedChatClient("primary", proxy.ChatClient("retry-after-zero.llm.test")),
            cronlyn =>
            {
                cronlyn.AddAI(ai => ai.AddModel("default", chatClientKey: "primary"));
                cronlyn.AddSummarizeTicketJob();
            });

        var id = await app.EnqueueAsync<SummarizeTicket>(new Ticket("Please refund order 42."));

        (await app.FinishedAsync(id)).State.ShouldBe(JobState.Succeeded);
        (await app.AttemptsAsync(id)).Select(a => a.Outcome).ShouldBe([AttemptOutcome.Throttled, AttemptOutcome.Succeeded]);
        var requests = Requests(await proxy.EventsAsync("retry-after-zero.llm.test", 2));
        requests.Count.ShouldBe(2);
        (requests[1].Timestamp - requests[0].Timestamp).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Throttling_for_more_than_one_hour_in_total_dead_letters_with_CRN_LLM_RATE_LIMITED()
    {
        DevProxy.SkipUnlessInstalled();
        await using var app = await App.StartAsync(
            services => services.AddKeyedChatClient("primary", proxy.ChatClient("rate-limited-for-an-hour.llm.test")),
            cronlyn =>
            {
                cronlyn.AddAI(ai => ai.AddModel("default", chatClientKey: "primary"));
                cronlyn.AddSummarizeTicketJob();
            });

        var id = await app.EnqueueAsync<SummarizeTicket>(new Ticket("Please refund order 42."));

        var job = await app.FinishedAsync(id);
        job.State.ShouldBe(JobState.DeadLettered);
        job.ErrorCode.ShouldBe("CRN-LLM-RATE-LIMITED");
        var attempts = await app.AttemptsAsync(id);
        attempts.Select(a => a.Outcome).ShouldBe([AttemptOutcome.Throttled, AttemptOutcome.Failed]);
        attempts[1].ExceptionDetails!.ShouldContain("System.ClientModel.ClientResultException");

        // 2 s, then 3599 s: the second 429 takes the total over 1 hour, so the job does not wait for it.
        var requests = Requests(await proxy.EventsAsync("rate-limited-for-an-hour.llm.test", 2));
        requests.Count.ShouldBe(2);
        (requests[1].Timestamp - requests[0].Timestamp).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Jobs_sharing_a_rate_limited_chat_client_never_call_before_Retry_After_and_never_spend_a_retry()
    {
        DevProxy.SkipUnlessInstalled();
        var wire = new Wire(together: 4); // the first calls of the 4 jobs in one 2-second window: 1 goes through, 3 are throttled
        await using var app = await App.StartAsync(
            services => services.AddKeyedChatClient("primary", proxy.ChatClient("rate-limiting.llm.test", wire)),
            cronlyn =>
            {
                cronlyn.AddAI(ai => ai.AddModel("default", chatClientKey: "primary"));
                cronlyn.AddSummarizeTicketJob(job => job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1)));
            });

        // RateLimitingPlugin lets 1 call through per 2-second window and answers the others 429 with Retry-After.
        JobId[] ids = [.. await Task.WhenAll(Enumerable.Range(1, 4).Select(i => app.EnqueueAsync<SummarizeTicket>(new Ticket($"Refund order {i}."))))];

        foreach (var id in ids)
        {
            (await app.FinishedAsync(id)).State.ShouldBe(JobState.Succeeded);
            var attempts = await app.AttemptsAsync(id);
            attempts[^1].Outcome.ShouldBe(AttemptOutcome.Succeeded);
            attempts.SkipLast(1).ShouldAllBe(a => a.Outcome == AttemptOutcome.Throttled && !a.CountsTowardRetries);
        }

        var events = await proxy.EventsAsync("rate-limiting.llm.test", 4);
        events.Count(e => e is { Type: "mock", Plugin: "MockResponsePlugin" }).ShouldBe(4); // one billed call per job
        events.ShouldContain(e => e.Plugin == "RateLimitingPlugin", "RateLimitingPlugin never throttled: the test proved nothing");

        // Each job's next call waits for the Retry-After of the 429 it got (calls are told apart by their ticket text).
        foreach (var calls in wire.Calls.GroupBy(c => c.Body[c.Body.IndexOf("Refund order", StringComparison.Ordinal)..][..14]))
        {
            calls.Count(c => c.Status == 200).ShouldBe(1);
            foreach (var (throttled, next) in calls.Zip(calls.Skip(1)))
            {
                throttled.Status.ShouldBe(429);
                throttled.RetryAfter.ShouldNotBeNull();
                (next.SentAt - throttled.AnsweredAt).ShouldBeGreaterThanOrEqualTo(throttled.RetryAfter.Value, $"{calls.Key}: called again before Retry-After elapsed");
            }
        }
    }

    [Fact]
    public async Task Three_consecutive_5xx_switch_the_job_to_the_fallback_model()
    {
        DevProxy.SkipUnlessInstalled();
        await using var app = await StartWithFallbackAsync(proxy.ChatClient("unavailable.llm.test"), "unavailable.backup.llm.test");

        var id = await app.EnqueueAsync<SummarizeTicket>(new Ticket("Please refund order 42."));

        (await app.FinishedAsync(id)).State.ShouldBe(JobState.Succeeded);
        var attempts = await app.AttemptsAsync(id);
        attempts.Select(a => a.Outcome).ShouldBe([AttemptOutcome.Failed, AttemptOutcome.Failed, AttemptOutcome.Failed, AttemptOutcome.Succeeded]);
        attempts.Take(3).ShouldAllBe(a => a.ExceptionType == "System.ClientModel.ClientResultException" && !a.Metadata.ContainsKey("llm.fallback"));
        attempts.Take(3).ShouldAllBe(a => a.ExceptionMessage!.StartsWith("HTTP 500") || a.ExceptionMessage.StartsWith("HTTP 502") || a.ExceptionMessage.StartsWith("HTTP 503"));
        AssertRanOnFallback(attempts[3]);

        Requests(await proxy.EventsAsync("unavailable.llm.test", 3)).Count.ShouldBe(3);
        Requests(await proxy.EventsAsync("unavailable.backup.llm.test", 1)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_provider_slower_than_the_network_timeout_counts_as_unavailable_and_triggers_the_fallback()
    {
        DevProxy.SkipUnlessInstalled();
        // LatencyPlugin delays every answer of slow.llm.test by 1.5 to 1.7 s.
        await using var app = await StartWithFallbackAsync(proxy.ChatClient("slow.llm.test", networkTimeout: TimeSpan.FromMilliseconds(500)), "slow.backup.llm.test");

        var id = await app.EnqueueAsync<SummarizeTicket>(new Ticket("Please refund order 42."));

        (await app.FinishedAsync(id)).State.ShouldBe(JobState.Succeeded);
        var attempts = await app.AttemptsAsync(id);
        attempts.Select(a => a.Outcome).ShouldBe([AttemptOutcome.Failed, AttemptOutcome.Failed, AttemptOutcome.Failed, AttemptOutcome.Succeeded]);
        attempts.Take(3).ShouldAllBe(a => a.ExceptionType == typeof(TaskCanceledException).FullName);
        AssertRanOnFallback(attempts[3]);
        Requests(await proxy.EventsAsync("slow.llm.test", 3)).Count.ShouldBe(3);
        Requests(await proxy.EventsAsync("slow.backup.llm.test", 1)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_malformed_response_body_counts_as_unavailable_and_triggers_the_fallback()
    {
        DevProxy.SkipUnlessInstalled();
        await using var app = await StartWithFallbackAsync(proxy.ChatClient("malformed.llm.test"), "malformed.backup.llm.test");

        var id = await app.EnqueueAsync<SummarizeTicket>(new Ticket("Please refund order 42."));

        (await app.FinishedAsync(id)).State.ShouldBe(JobState.Succeeded);
        var attempts = await app.AttemptsAsync(id);
        attempts.Select(a => a.Outcome).ShouldBe([AttemptOutcome.Failed, AttemptOutcome.Failed, AttemptOutcome.Failed, AttemptOutcome.Succeeded]);
        attempts.Take(3).ShouldAllBe(a => a.ErrorCode == null); // not the model's output: no CRN-LLM-INVALID-OUTPUT
        AssertRanOnFallback(attempts[3]);
        Requests(await proxy.EventsAsync("malformed.llm.test", 3)).Count.ShouldBe(3);
        Requests(await proxy.EventsAsync("malformed.backup.llm.test", 1)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Invalid_structured_output_is_retried_with_the_error_then_dead_letters_with_CRN_LLM_INVALID_OUTPUT()
    {
        DevProxy.SkipUnlessInstalled();
        var wire = new Wire();
        await using var app = await App.StartAsync(
            services => services.AddKeyedChatClient("primary", proxy.ChatClient("invalid.llm.test", wire)),
            cronlyn =>
            {
                cronlyn.AddAI(ai => ai.AddModel("default", chatClientKey: "primary"));
                cronlyn.AddSummarizeTicketJob(job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.FromMilliseconds(100)));
            });

        var id = await app.EnqueueAsync<SummarizeTicket>(new Ticket("Please refund order 42."));

        var job = await app.FinishedAsync(id);
        job.State.ShouldBe(JobState.DeadLettered);
        job.ErrorCode.ShouldBe("CRN-LLM-INVALID-OUTPUT");
        var attempts = await app.AttemptsAsync(id);
        attempts.Count.ShouldBe(1); // not through the retry policy
        attempts[0].Metadata["llm.input_tokens"].ShouldBe("360");
        attempts[0].Metadata["llm.output_tokens"].ShouldBe("90");

        Requests(await proxy.EventsAsync("invalid.llm.test", 3)).Count.ShouldBe(3); // 1 call + 2 structured-output retries
        wire.Bodies.Count.ShouldBe(3);
        wire.Bodies[0].ShouldNotContain("does not match the JSON schema");
        wire.Bodies[1].ShouldContain("does not match the JSON schema");
        wire.Bodies[2].ShouldContain("does not match the JSON schema");
    }

    [Fact]
    public async Task A_token_budget_reached_dead_letters_with_CRN_LLM_BUDGET_EXCEEDED_without_another_call()
    {
        DevProxy.SkipUnlessInstalled();
        var wire = new Wire();
        await using var app = await App.StartAsync(
            services => services.AddKeyedChatClient("primary", proxy.ChatClient("budget.llm.test", wire)),
            cronlyn =>
            {
                cronlyn.AddAI(ai => ai.AddModel("default", chatClientKey: "primary"));
                cronlyn.AddSummarizeTicketJob(job => job.TokenBudget = 500);
            });

        var id = await app.EnqueueAsync<SummarizeTicket>(new Ticket("Please refund order 42."));

        var job = await app.FinishedAsync(id);
        job.State.ShouldBe(JobState.DeadLettered);
        job.ErrorCode.ShouldBe("CRN-LLM-BUDGET-EXCEEDED");
        var attempts = await app.AttemptsAsync(id);
        attempts.Count.ShouldBe(1);
        attempts[0].Metadata["llm.input_tokens"].ShouldBe("600");
        attempts[0].Metadata["llm.output_tokens"].ShouldBe("100");

        // Each invalid answer costs 300 + 50 tokens: after 2 calls, 700 of 500 are used and no third call is made.
        Requests(await proxy.EventsAsync("budget.llm.test", 2)).Count.ShouldBe(2);
        wire.Bodies.Count.ShouldBe(2);
        wire.Bodies[0].ShouldContain("\"max_completion_tokens\":500");
        wire.Bodies[1].ShouldContain("\"max_completion_tokens\":150");
    }

    [Fact]
    public async Task A_failure_after_the_output_arrived_reuses_the_stored_output_and_bills_one_call()
    {
        DevProxy.SkipUnlessInstalled();
        await using var app = await App.StartAsync(
            services => services.AddKeyedChatClient("primary", proxy.ChatClient("stored.llm.test")),
            cronlyn =>
            {
                cronlyn.AddAI(ai => ai.AddModel("default", chatClientKey: "primary"));
                cronlyn.AddSummarizeTicketIntoAFlakyStoreJob(job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.FromMilliseconds(100)));
            });

        var id = await app.EnqueueAsync<SummarizeTicketIntoAFlakyStore>(new Ticket("Please refund order 42."));

        var job = await app.FinishedAsync(id);
        job.State.ShouldBe(JobState.Succeeded);
        JsonSerializer.Deserialize<TicketSummary>(job.Result!, JsonSerializerOptions.Web)!.Title.ShouldBe("Refund request");
        var attempts = await app.AttemptsAsync(id);
        attempts.Select(a => a.Outcome).ShouldBe([AttemptOutcome.Failed, AttemptOutcome.Succeeded]);
        attempts[0].ExceptionType.ShouldBe(typeof(IOException).FullName);

        await Task.Delay(500, Cancellation); // a second call would have been logged by now
        Requests(await proxy.EventsAsync("stored.llm.test", 1)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Reaching_the_daily_cost_limit_logs_CostLimitReached_and_holds_the_queue_until_the_next_UTC_day()
    {
        DevProxy.SkipUnlessInstalled();
        var logs = new LogCapture();
        await using var app = await App.StartAsync(
            services => services.AddKeyedChatClient("primary", proxy.ChatClient("costly.llm.test")),
            cronlyn =>
            {
                cronlyn.Queues = ["default", "ai"];
                cronlyn.AddAI(ai =>
                {
                    ai.AddModel("default", chatClientKey: "primary", model => model.Price = new ModelPrice(InputPerMillionTokens: 2.50m, OutputPerMillionTokens: 10m, Currency: "EUR"));
                    ai.CostLimit(queue: "ai", perUtcDay: 0.005m, currency: "EUR");
                });
                cronlyn.AddSummarizeTicketJob(job => job.Queue = "ai");
            },
            logs);

        // 1000 input and 500 output tokens: 0.0025 + 0.005 = 0.0075 EUR, over the 0.005 EUR limit.
        var first = await app.EnqueueAsync<SummarizeTicket>(new Ticket("Please refund order 42."));
        (await app.FinishedAsync(first)).State.ShouldBe(JobState.Succeeded);
        logs.Entries.ShouldHaveSingleItem().ShouldBe(new LogEntry("CostLimitReached", LogLevel.Warning));

        var second = await app.EnqueueAsync<SummarizeTicket>(new Ticket("Please refund order 43."));
        await app.EventuallyAsync(async () => (await app.AttemptsAsync(second)).Any(a => a.Outcome is not null), "the second job's first attempt to end");
        var held = await app.Storage.GetJobAsync(second, Cancellation);
        held!.State.ShouldBe(JobState.Scheduled);
        held.DueAt.ShouldBe(new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(1), TimeSpan.Zero));
        (await app.AttemptsAsync(second)).ShouldHaveSingleItem().Outcome.ShouldBe(AttemptOutcome.Throttled);

        await Task.Delay(500, Cancellation);
        Requests(await proxy.EventsAsync("costly.llm.test", 1)).Count.ShouldBe(1);
    }

    private Task<App> StartWithFallbackAsync(IChatClient primary, string backupHost) => App.StartAsync(
        services =>
        {
            services.AddKeyedChatClient("primary", primary);
            services.AddKeyedChatClient("backup", proxy.ChatClient(backupHost));
        },
        cronlyn =>
        {
            cronlyn.AddAI(ai =>
            {
                ai.AddModel("default", chatClientKey: "primary", model => model.FallbackTo = "backup");
                ai.AddModel("backup", chatClientKey: "backup");
            });
            cronlyn.AddSummarizeTicketJob(job => job.Retry = RetryPolicy.Exponential(5, TimeSpan.FromMilliseconds(100)));
        });

    private static void AssertRanOnFallback(JobAttempt attempt)
    {
        attempt.Metadata["llm.fallback"].ShouldBe("default -> backup");
        attempt.Metadata["llm.alias"].ShouldBe("backup");
        attempt.Metadata["llm.model"].ShouldBe("mock-backup");
    }

    private static List<ProxyEvent> Requests(IEnumerable<ProxyEvent> events) => [.. events.Where(e => e.Type == "request").OrderBy(e => e.Timestamp)];
}

/// <summary>A started Cronlyn host with in-memory storage, and helpers to follow its jobs.</summary>
internal sealed class App(IHost host) : IAsyncDisposable
{
    public IJobStorage Storage { get; } = host.Services.GetRequiredService<IJobStorage>();

    public static async Task<App> StartAsync(Action<IServiceCollection> clients, Action<CronlynBuilder> configure, LogCapture? logs = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }

        clients(builder.Services);
        builder.Services.AddCronlyn(configure);
        var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        return new App(host);
    }

    public async Task<JobId> EnqueueAsync<TJob>(Ticket ticket) where TJob : class
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IJobScheduler>().EnqueueAsync<TJob>(ticket, cancellationToken: TestContext.Current.CancellationToken);
    }

    public async Task<IReadOnlyList<JobAttempt>> AttemptsAsync(JobId id)
        => [.. (await Storage.GetAttemptsAsync(id, TestContext.Current.CancellationToken)).OrderBy(a => a.Number)];

    public async Task<JobExecution> FinishedAsync(JobId id)
    {
        JobExecution? job = null;
        await EventuallyAsync(async () => (job = await Storage.GetJobAsync(id, TestContext.Current.CancellationToken)) is { State: JobState.Succeeded or JobState.DeadLettered }, $"job {id} to finish");
        return job!;
    }

    public async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }

            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await host.StopAsync(CancellationToken.None);
        host.Dispose();
    }
}

internal sealed record LogEntry(string? EventName, LogLevel Level);

/// <summary>Keeps the events Cronlyn.AI logs (category <c>Cronlyn.AI.*</c>).</summary>
internal sealed class LogCapture : ILoggerProvider
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();

    public IReadOnlyList<LogEntry> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName.StartsWith("Cronlyn.AI.", StringComparison.Ordinal) ? _entries : null);

    public void Dispose()
    {
    }

    private sealed class Logger(ConcurrentQueue<LogEntry>? entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => entries is not null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => entries?.Enqueue(new LogEntry(eventId.Name, logLevel));
    }
}

public sealed record Ticket(string Text);

public sealed record TicketSummary(string Title, string Category, string[] ActionItems);

[CronlynJob("chaos-summarize-ticket")]
public sealed class SummarizeTicket : LlmJob<Ticket, TicketSummary>
{
    protected override IEnumerable<ChatMessage> BuildPrompt(Ticket payload) =>
    [
        new(ChatRole.System, "Summarize the support ticket. Category: one of billing, bug, question."),
        new(ChatRole.User, payload.Text),
    ];
}

/// <summary>Its first <see cref="HandleOutputAsync"/> fails, after the model's output has arrived.</summary>
[CronlynJob("chaos-summarize-ticket-into-a-flaky-store")]
public sealed class SummarizeTicketIntoAFlakyStore : LlmJob<Ticket, TicketSummary>
{
    private static int _saves;

    protected override IEnumerable<ChatMessage> BuildPrompt(Ticket payload) =>
    [
        new(ChatRole.System, "Summarize the support ticket. Category: one of billing, bug, question."),
        new(ChatRole.User, payload.Text),
    ];

    protected override Task HandleOutputAsync(Ticket payload, TicketSummary output, CancellationToken cancellationToken)
        => Interlocked.Increment(ref _saves) == 1 ? throw new IOException("The ticket store is unavailable.") : Task.CompletedTask;
}
