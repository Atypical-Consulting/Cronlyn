using System.Reflection;
using System.Text.Json;
using Cronlyn.AI;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>docs/llm-jobs.md: token budgets and daily cost limits.</summary>
public class LlmCostTests
{
    private static readonly string ValidReceipt = JsonSerializer.Serialize(new Receipt("R-1", new Money(1, "EUR")), JsonSerializerOptions.Web);

    private static Task<TestHost> StartAsync(
        FakeChatClient chat, Action<CronlynAIBuilder> ai, Action<JobBuilder<Ticket>>? job = null, Func<MethodInfo, object?[], object?>? storage = null)
        => TestHost.StartAsync(
            cronlyn => cronlyn.AddSummarizeJob(j => job?.Invoke(j)).AddAI(ai),
            services =>
            {
                services.AddChatClient(chat);
                if (storage is not null)
                {
                    services.AddSingleton(StorageProxy.Create(new InMemoryJobStorage(), storage));
                }
            });

    /// <summary>Fails every write of the dashboard's LLM usage (its counters and lists), and lets everything else through.</summary>
    private static object? FailUsageWrites(MethodInfo method, object?[] args) => (method.Name, args[0], args.ElementAtOrDefault(1)) switch
    {
        (nameof(IJobStorage.IncrementCounterAsync), string key, long delta) when delta != 0 && key.Contains(":usage:", StringComparison.Ordinal)
            => Task.FromException<long>(new InvalidOperationException("The usage counters are down.")),
        (nameof(IJobStorage.SetValueAsync), _, string key) when key.StartsWith("usage:", StringComparison.Ordinal)
            => Task.FromException(new InvalidOperationException("The usage lists are down.")),
        _ => null,
    };

    private static async Task<long> SpentAsync(TestHost host, string queue)
    {
        var day = LlmRuntime.UtcDay(host.Clock.GetUtcNow());
        return await host.Storage.IncrementCounterAsync(LlmRuntime.CostKey(queue, day), 0, day.AddDays(2));
    }

    [Theory]
    [InlineData("1.2345675", 1_234_568)]
    [InlineData("1.2345665", 1_234_566)]
    [InlineData("-0.0000005", 0)]
    [InlineData("-0.0000015", -2)]
    [InlineData("0.0000004", 0)]
    [InlineData("12", 12_000_000)]
    public void Micros_round_to_the_nearest_millionth_and_halves_to_even(string amount, long micros) =>
        LlmRuntime.ToMicros(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)).ShouldBe(micros);

    [Fact]
    public void The_cost_day_is_the_UTC_day()
    {
        var day = LlmRuntime.UtcDay(new DateTimeOffset(2026, 12, 5, 1, 30, 0, TimeSpan.FromHours(2)));
        day.ShouldBe(new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));
        day.Offset.ShouldBe(TimeSpan.Zero);
        LlmRuntime.CostKey("emails", day).ShouldBe("cronlyn.ai:cost:emails:20261204");
    }

    [Fact]
    public async Task Each_call_adds_its_estimated_cost_to_the_queue_counter_of_the_UTC_day()
    {
        // 120 000 input tokens at 2.5 per million and 30 000 output tokens at 10 per million: 0.30 + 0.30 = 0.60.
        var chat = new FakeChatClient(_ => FakeChatClient.Answer(ValidReceipt, 120_000, 30_000));
        await using var host = await StartAsync(chat, ai => ai.AddModel("default", configure: m => m.Price = new ModelPrice(2.5m, 10m, "USD")).CostLimit("default", 1000m, "USD"));

        await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
        await host.Jobs.EnqueueAsync<Summarize>(new Ticket("U"));
        await host.RunUntilDoneAsync();

        (await SpentAsync(host, "default")).ShouldBe(1_200_000);
    }

    [Theory]
    [InlineData(999_999, false)]
    [InlineData(1_000_000, true)]
    [InlineData(1_000_001, true)]
    public async Task A_queue_at_or_over_its_daily_limit_holds_its_jobs_until_the_next_UTC_day(long spentMicros, bool held)
    {
        var chat = new FakeChatClient(_ => FakeChatClient.Answer(ValidReceipt, 0, 0));
        await using var host = await StartAsync(chat, ai => ai.AddModel("default").CostLimit("default", 1m, "USD"));
        var day = LlmRuntime.UtcDay(host.Clock.GetUtcNow());
        await host.Storage.IncrementCounterAsync(LlmRuntime.CostKey("default", day), spentMicros, day.AddDays(2));

        var id = await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
        await host.RunUntilDoneAsync(maxClockMoves: 0);

        var job = (await host.Storage.GetJobAsync(id))!;
        if (!held)
        {
            chat.Calls.ShouldHaveSingleItem();
            job.State.ShouldBe(JobState.Succeeded);
            return;
        }

        chat.Calls.ShouldBeEmpty();
        (job.State, job.DueAt).ShouldBe((JobState.Scheduled, day.AddDays(1)));
        (await host.Storage.GetAttemptsAsync(id)).ShouldHaveSingleItem().Outcome.ShouldBe(AttemptOutcome.Throttled);
        await host.RunUntilDoneAsync();
        (await host.Storage.GetJobAsync(id))!.State.ShouldBe(JobState.Succeeded);
        chat.Calls.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(1000, 300, 4, CronlynErrorCodes.LlmBudgetExceeded)]
    [InlineData(900, 300, 3, CronlynErrorCodes.LlmBudgetExceeded)]
    [InlineData(5000, 100, 11, CronlynErrorCodes.LlmInvalidOutput)]
    public async Task The_token_budget_caps_each_call_and_stops_the_execution_once_used(int budget, int perCall, int calls, string code)
    {
        // Every answer is invalid, so the job keeps calling (up to 10 structured-output retries) until the budget stops it.
        var chat = new FakeChatClient(_ => FakeChatClient.Answer("not json", perCall / 2, perCall - perCall / 2));
        await using var host = await StartAsync(chat, ai => ai.AddModel("default"), job =>
        {
            job.TokenBudget = budget;
            job.StructuredOutputRetries = 10;
        });

        var id = await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
        await host.RunUntilDoneAsync();

        chat.Calls.Select(c => c!.MaxOutputTokens).ShouldBe(Enumerable.Range(0, calls).Select(i => (int?)(budget - i * perCall)));
        (await host.Storage.GetJobAsync(id))!.State.ShouldBe(JobState.DeadLettered);
        (await host.Storage.GetAttemptsAsync(id)).ShouldHaveSingleItem().ErrorCode.ShouldBe(code);
    }

    [Fact]
    public async Task Without_a_cost_limit_on_the_queue_nothing_is_counted()
    {
        var chat = new FakeChatClient(_ => FakeChatClient.Answer(ValidReceipt, 1000, 1000));
        await using var host = await StartAsync(chat, ai => ai.AddModel("default", configure: m => m.Price = new ModelPrice(5, 15, "USD")).CostLimit("other", 1m, "USD"));
        await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
        await host.RunUntilDoneAsync();
        (await SpentAsync(host, "default")).ShouldBe(0);
        chat.Calls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Without_a_budget_calls_are_not_capped()
    {
        var chat = new FakeChatClient(n => FakeChatClient.Answer(n < 3 ? "{" : ValidReceipt, 10_000, 10_000));
        await using var host = await StartAsync(chat, ai => ai.AddModel("default"));
        var id = await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
        await host.RunUntilDoneAsync();
        chat.Calls.Count.ShouldBe(3);
        foreach (var c in chat.Calls) { c!.MaxOutputTokens.ShouldBeNull(); }
        ((await host.Storage.GetJobAsync(id))!.State).ShouldBe(JobState.Succeeded);
    }

    [Fact]
    public async Task Each_call_adds_its_tokens_and_cost_to_the_usage_of_its_job_and_model_for_the_UTC_day()
    {
        // The first answer is invalid, so the execution makes 2 calls: 3 000 input and 600 output tokens at 2.5 and 10 per million, 0.0135 EUR.
        var chat = new FakeChatClient(n => FakeChatClient.Answer(n == 1 ? "{" : ValidReceipt, 1500, 300));
        await using var host = await StartAsync(chat, ai => ai.AddModel("default", configure: m => m.Price = new ModelPrice(2.5m, 10m, "EUR")));
        await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
        await host.RunUntilDoneAsync();

        var usage = await LlmSpend.ReadUsageAsync(host.Storage, host.Clock.GetUtcNow());
        usage.Rows.ShouldBe([new LlmUsageRow("summarize", "default", "EUR", 2, 3000, 600, 0.0135m)]);
        usage.BudgetHits.ShouldBeEmpty();
        usage.LimitsReached.ShouldBeEmpty();
        (await LlmSpend.ReadUsageAsync(host.Storage, host.Clock.GetUtcNow().AddDays(1))).Rows.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_model_without_a_price_counts_calls_and_tokens_but_no_cost()
    {
        var chat = new FakeChatClient(_ => FakeChatClient.Answer(ValidReceipt, 100, 20));
        await using var host = await StartAsync(chat, ai => ai.AddModel("default"));
        await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
        await host.RunUntilDoneAsync();

        (await LlmSpend.ReadUsageAsync(host.Storage, host.Clock.GetUtcNow())).Rows.ShouldBe([new LlmUsageRow("summarize", "default", null, 1, 100, 20, 0)]);
    }

    [Fact]
    public async Task A_budget_hit_records_the_tokens_used_and_the_budget()
    {
        var chat = new FakeChatClient(_ => FakeChatClient.Answer("not json", 500, 201));
        await using var host = await StartAsync(chat, ai => ai.AddModel("default"), job => job.TokenBudget = 600);
        await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
        await host.RunUntilDoneAsync();

        var usage = await LlmSpend.ReadUsageAsync(host.Storage, host.Clock.GetUtcNow());
        usage.BudgetHits.ShouldBe(new Dictionary<string, (long, long)> { ["summarize"] = (701, 600) });
        usage.Rows.ShouldHaveSingleItem().Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_queue_that_reaches_its_cost_limit_records_the_limit_and_its_currency()
    {
        // 1 000 input and 200 output tokens at 2.5 and 10 per million: 0.0045 EUR, over the 0.004 EUR limit.
        var chat = new FakeChatClient(_ => FakeChatClient.Answer(ValidReceipt, 1000, 200));
        await using var host = await StartAsync(chat, ai => ai.AddModel("default", configure: m => m.Price = new ModelPrice(2.5m, 10m, "EUR")).CostLimit("default", 0.004m, "EUR"));
        await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
        await host.RunUntilDoneAsync();

        (await LlmSpend.ReadUsageAsync(host.Storage, host.Clock.GetUtcNow())).LimitsReached
            .ShouldBe(new Dictionary<string, (decimal, string)> { ["default"] = (0.004m, "EUR") });
    }

    [Fact]
    public async Task A_usage_write_that_fails_after_a_paid_call_does_not_fail_the_attempt_nor_call_again()
    {
        var chat = new FakeChatClient(_ => FakeChatClient.Answer(ValidReceipt, 1000, 200));
        await using var host = await StartAsync(chat, ai => ai.AddModel("default", configure: m => m.Price = new ModelPrice(2.5m, 10m, "EUR")).CostLimit("default", 0.004m, "EUR"), storage: FailUsageWrites);
        var id = await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
        await host.RunUntilDoneAsync();

        (await host.Storage.GetJobAsync(id))!.State.ShouldBe(JobState.Succeeded);
        (await host.Storage.GetAttemptsAsync(id)).ShouldHaveSingleItem().Outcome.ShouldBe(AttemptOutcome.Succeeded);
        chat.Calls.ShouldHaveSingleItem();
        (await SpentAsync(host, "default")).ShouldBe(4500);
    }

    [Fact]
    public async Task A_budget_hit_whose_usage_write_fails_still_stops_with_the_budget_error()
    {
        var chat = new FakeChatClient(_ => FakeChatClient.Answer("not json", 500, 201));
        await using var host = await StartAsync(chat, ai => ai.AddModel("default"), job => job.TokenBudget = 600, FailUsageWrites);
        var id = await host.Jobs.EnqueueAsync<Summarize>(new Ticket("T"));
        await host.RunUntilDoneAsync();

        (await host.Storage.GetAttemptsAsync(id)).ShouldHaveSingleItem().ErrorCode.ShouldBe(CronlynErrorCodes.LlmBudgetExceeded);
        chat.Calls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Two_queues_that_reach_their_cost_limit_at_the_same_instant_are_both_recorded()
    {
        // Both writers read the day's list of limits before either writes it, the race two nodes can run into.
        var storage = new InMemoryJobStorage();
        var readers = 0;
        var bothRead = new TaskCompletionSource();
        async Task<string?> HoldAsync(Task<string?> read)
        {
            var value = await read;
            if (Interlocked.Increment(ref readers) == 2)
            {
                bothRead.SetResult();
            }

            await bothRead.Task.WaitAsync(TimeSpan.FromSeconds(1)).ContinueWith(_ => { }, TaskScheduler.Default);
            return value;
        }

        var gated = StorageProxy.Create(storage, (method, args) => method.Name == nameof(IJobStorage.GetValueAsync) && readers < 2
            ? HoldAsync((Task<string?>)method.Invoke(storage, args)!)
            : null);
        var now = TestHost.Start;
        await Task.WhenAll(
            Task.Run(() => LlmSpend.CostLimitReachedAsync(gated, "emails", now, 1m, "EUR")),
            Task.Run(() => LlmSpend.CostLimitReachedAsync(gated, "reports", now, 2m, "EUR")));

        (await LlmSpend.ReadUsageAsync(storage, now)).LimitsReached
            .ShouldBe(new Dictionary<string, (decimal, string)> { ["emails"] = (1m, "EUR"), ["reports"] = (2m, "EUR") }, ignoreOrder: true);
    }

    [Theory]
    [InlineData("a:b", "c", "a", "b:c")]
    [InlineData("summarize", "llama3:8b", "summarize:llama3", "8b")]
    [InlineData("tab\tjob", "line\nbreak", "tab", "job")]
    public async Task Names_with_a_colon_tab_or_newline_keep_rows_of_their_own(string job, string model, string otherJob, string otherModel)
    {
        var storage = new InMemoryJobStorage();
        var now = TestHost.Start;
        await LlmSpend.AddCallAsync(storage, job, model, now, 100, 20, "EUR", 0.5m);
        await LlmSpend.AddCallAsync(storage, otherJob, otherModel, now, 300, 40, "EUR", 0.25m);
        await LlmSpend.BudgetExceededAsync(storage, job, now, 700, 600);

        var usage = await LlmSpend.ReadUsageAsync(storage, now);
        usage.Rows.ShouldBe([new LlmUsageRow(job, model, "EUR", 1, 100, 20, 0.5m), new LlmUsageRow(otherJob, otherModel, "EUR", 1, 300, 40, 0.25m)], ignoreOrder: true);
        usage.BudgetHits.ShouldBe(new Dictionary<string, (long, long)> { [job] = (700, 600) });
    }

    [Fact]
    public void HTTP_429_is_recognized_anywhere_in_the_exception_chain()
    {
        var now = TestHost.Start;
        LlmRuntime.IsRateLimited(new HttpRequestException("slow down", null, System.Net.HttpStatusCode.TooManyRequests), now, out var retryAfter).ShouldBeTrue();
        retryAfter.ShouldBeNull();
        LlmRuntime.IsRateLimited(new InvalidOperationException("wrapped", new HttpRequestException("x", null, System.Net.HttpStatusCode.TooManyRequests)), now, out _).ShouldBeTrue();
        LlmRuntime.IsRateLimited(new HttpRequestException("down", null, System.Net.HttpStatusCode.ServiceUnavailable), now, out _).ShouldBeFalse();
        LlmRuntime.IsRateLimited(new TimeoutException(), now, out _).ShouldBeFalse();
    }

    [Fact]
    public void A_cost_limit_in_another_currency_than_a_model_price_is_refused()
    {
        var services = new ServiceCollection();
        var error = Should.Throw<InvalidOperationException>(() => services.AddCronlyn(cronlyn =>
            cronlyn.AddAI(ai => ai.AddModel("default", configure: m => m.Price = new ModelPrice(1, 2, "EUR")).CostLimit("default", 5, "USD"))));
        error.Message.ShouldContain("EUR");
        error.Message.ShouldContain("USD");
        Should.NotThrow(() => new ServiceCollection().AddCronlyn(cronlyn =>
            cronlyn.AddAI(ai => ai.AddModel("default", configure: m => m.Price = new ModelPrice(1, 2, "USD")).AddModel("free").CostLimit("default", 5, "USD"))));
    }
}

/// <summary>An <see cref="IJobStorage"/> that asks a function first: a result replaces the call, null lets it through to the inner storage.</summary>
public class StorageProxy : DispatchProxy
{
    private IJobStorage _inner = null!;
    private Func<MethodInfo, object?[], object?> _around = null!;

    internal static IJobStorage Create(IJobStorage inner, Func<MethodInfo, object?[], object?> around)
    {
        var proxy = Create<IJobStorage, StorageProxy>();
        ((StorageProxy)(object)proxy)._inner = inner;
        ((StorageProxy)(object)proxy)._around = around;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        try
        {
            return _around(targetMethod!, args ?? []) ?? targetMethod!.Invoke(_inner, args);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
            return null;
        }
    }
}
