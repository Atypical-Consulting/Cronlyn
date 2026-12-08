using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Cronlyn.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.AI;

/// <summary>LLMJobs.feature. Every provider call goes to <see cref="CronlynTestContext.ChatClient"/> (a <see cref="ScriptedChatClient"/>).</summary>
[Binding]
public sealed class LlmJobSteps(CronlynTestContext context)
{
    private const string InvalidOutputPrefix = "Your previous answer does not match the JSON schema:";

    private readonly ConcurrentQueue<Activity> _activities = new();
    private readonly LogRecorder _logs = new();
    private ActivityListener? _listener;
    private DateTimeOffset _throttledAt;
    private JobId _firstJob;
    private Func<AIFunction>? _asAIFunction;

    private ScriptedChatClient Client => context.ChatClient ?? throw new InvalidOperationException("No chat client in this scenario.");

    // ------------------------------------------------------------------ run an LLM job

    [Given(@"^a job ""([^""]+)"" of type LlmJob<TicketPayload, TicketSummary>$")]
    public async Task GivenALlmJob(string name)
    {
        name.ShouldBe(CronlynTestContext.SummarizeTicketJobName);
        context.RegisterSummarizeTicket();

        // "When the job runs" (shared) runs the job a Given stored: this one.
        await context.EnqueueTicketAsync();
    }

    [Then(@"^the model output is parsed into a TicketSummary object$")]
    public async Task ThenTheOutputIsParsed()
    {
        var job = await SettledJobAsync();
        job.State.ShouldBe(JobState.Succeeded);
        var output = context.LlmHooks.Outputs.ShouldHaveSingleItem();
        (output.Title, output.Category, output.ActionItems.ShouldHaveSingleItem()).ShouldBe(("Refund not received", "billing", "Refund order 981"));
        JsonSerializer.Deserialize<TicketSummary>(job.Result!, JsonSerializerOptions.Web)!.Title.ShouldBe("Refund not received");
    }

    [Then(@"^the job result stores the input tokens, output tokens and model name$")]
    public async Task ThenUsageIsStored()
    {
        var attempt = (await AttemptsAsync())[^1];
        attempt.Metadata["llm.input_tokens"].ShouldBe("10");
        attempt.Metadata["llm.output_tokens"].ShouldBe("10");
        attempt.Metadata["llm.model"].ShouldBe("fake-model");
    }

    // ------------------------------------------------------------------ invalid structured output

    [Given(@"^""([^""]+)"" expects JSON matching the TicketSummary schema$")]
    public void GivenExpectsJson(string name)
    {
        name.ShouldBe(CronlynTestContext.SummarizeTicketJobName);
        context.RegisterSummarizeTicket();
    }

    [When(@"^the model returns invalid JSON on every call$")]
    public async Task WhenTheModelReturnsInvalidJson()
    {
        Client.Default = (_, _) => ScriptedChatClient.Respond("Sure! Here is the summary: refund pending.");
        await context.EnqueueTicketAsync();
        await context.RunPendingAsync();
    }

    [Then(@"^the call is retried (\d+) times with the validation error added to the prompt$")]
    public void ThenTheCallIsRetried(int retries)
    {
        var calls = Client.Calls;
        calls.Count.ShouldBe(1 + retries);
        foreach (var call in calls)
        {
            (call.Options?.ResponseFormat).ShouldBeOfType<ChatResponseFormatJson>().Schema.ShouldNotBeNull();
        }
        foreach (var call in calls.Skip(1))
        {
            var last = call.Messages[^1];
            last.Role.ShouldBe(ChatRole.User);
            last.Text.ShouldStartWith(InvalidOutputPrefix, Case.Sensitive);
            last.Text.Length.ShouldBeGreaterThan(InvalidOutputPrefix.Length + 20, $"The retry prompt carries no validation error: {last.Text}");
        }
    }

    [Then(@"^the job moves to ""([^""]+)"" with code ""([^""]+)""$")]
    public async Task ThenTheJobMovesToWithCode(string state, string code)
    {
        var job = await SettledJobAsync();
        job.State.ShouldBe(Enum.Parse<JobState>(state));
        job.ErrorCode.ShouldBe(code);
    }

    // ------------------------------------------------------------------ HTTP 429

    [Given(@"^the provider returns HTTP 429 with a Retry-After header of (\d+) seconds((?: to every call)?)$")]
    public void GivenTheProviderReturns429(int seconds, string everyCall)
    {
        context.RegisterSummarizeTicket();
        if (everyCall.Length == 0)
        {
            Client.Then((_, _) => throw ProviderErrors.TooManyRequests(seconds));
        }
        else
        {
            Client.Default = (_, _) => throw ProviderErrors.TooManyRequests(seconds);
        }
    }

    [Given(@"^the provider returns HTTP 429 without a Retry-After header$")]
    public void GivenTheProviderReturns429WithoutRetryAfter()
    {
        context.RegisterSummarizeTicket();
        Client.Then((_, _) => throw ProviderErrors.TooManyRequests());
    }

    [When(@"^the job fails with that response$")]
    public async Task WhenTheJobFailsWithThatResponse()
    {
        _throttledAt = context.Clock.GetUtcNow();
        _firstJob = await context.EnqueueTicketAsync();
        await context.WaitUntilIdleAsync();
        Client.Calls.ShouldHaveSingleItem();
    }

    [Then(@"^the job is rescheduled in (\d+) seconds?$")]
    public async Task ThenTheJobIsRescheduledIn(int seconds)
    {
        var job = await context.GetJobOrThrowAsync(_firstJob);
        job.State.ShouldBe(JobState.Scheduled);
        job.DueAt.ShouldBe(_throttledAt.AddSeconds(seconds));
    }

    [Then(@"^the attempt does not count toward the retry limit$")]
    public async Task ThenTheAttemptDoesNotCount()
    {
        var attempt = (await context.JobStorage.GetAttemptsAsync(_firstJob)).ShouldHaveSingleItem();
        attempt.Outcome.ShouldBe(AttemptOutcome.Throttled);
        attempt.CountsTowardRetries.ShouldBeFalse();
    }

    [Then(@"^other jobs using the same chat client are held back for (\d+) seconds$")]
    public async Task ThenOtherJobsAreHeldBack(int seconds)
    {
        var other = await context.EnqueueTicketAsync();
        await context.WaitUntilIdleAsync();
        Client.Calls.ShouldHaveSingleItem();
        var held = await context.GetJobOrThrowAsync(other);
        held.State.ShouldBe(JobState.Scheduled);
        held.DueAt.ShouldBe(_throttledAt.AddSeconds(seconds));

        await context.AdvanceAsync(TimeSpan.FromSeconds(seconds));
        Client.Calls.Count.ShouldBe(3);
        (await context.GetJobOrThrowAsync(_firstJob)).State.ShouldBe(JobState.Succeeded);
        (await context.GetJobOrThrowAsync(other)).State.ShouldBe(JobState.Succeeded);
    }

    [When(@"^the job has been throttled for more than 1 hour in total$")]
    public async Task WhenThrottledForMoreThanAnHour()
    {
        var start = context.Clock.GetUtcNow();
        await context.EnqueueTicketAsync();
        await context.RunPendingAsync(TimeSpan.FromHours(2));
        (context.Clock.GetUtcNow() - start).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromHours(1), "The job stopped before it was throttled for an hour.");
    }

    // ------------------------------------------------------------------ tokens per minute

    [Given(@"^the model alias ""([^""]+)"" has a limit of (\d+) tokens per minute((?: per key ""[^""]+"")?)$")]
    public void GivenATokensPerMinuteLimit(string alias, int limit, string perKey)
    {
        context.RegisterSummarizeTicket(perKey.Length == 0 ? null : job =>
        {
            perKey.Split('"')[1].ShouldBe("tenantId");
            job.RateLimitKey(p => p.TenantId);
        });
        context.ConfigureAI(ai => ai.Models[alias].TokensPerMinute = limit);
    }

    [When(@"^the calls of the current minute have used (\d+) tokens$")]
    public async Task WhenTheCallsHaveUsed(int tokens)
    {
        await UseTokensAsync("acme", tokens);
    }

    [Then(@"^the next jobs wait in the queue until the next minute instead of calling the provider$")]
    public async Task ThenTheNextJobsWait()
    {
        var nextMinute = NextMinute();
        var waiting = new List<JobId>();
        for (var i = 0; i < 3; i++)
        {
            waiting.Add(await context.EnqueueTicketAsync());
        }

        await context.WaitUntilIdleAsync();
        Client.Calls.ShouldHaveSingleItem();
        foreach (var id in waiting)
        {
            var job = await context.GetJobOrThrowAsync(id);
            (job.State, job.DueAt).ShouldBe((JobState.Scheduled, nextMinute));
        }

        await context.AdvanceToAsync(nextMinute);
        Client.Calls.Count.ShouldBe(4);
    }

    [Given(@"^tenant ""([^""]+)"" has used (\d+) tokens in the current minute and has (\d+) jobs waiting$")]
    public async Task GivenTenantHasUsedTokens(string tenant, int tokens, int waiting)
    {
        await UseTokensAsync(tenant, tokens);
        for (var i = 0; i < waiting; i++)
        {
            await context.EnqueueTicketAsync(tenant);
        }

        await context.WaitUntilIdleAsync();
        Client.Calls.ShouldHaveSingleItem();
    }

    [When(@"^tenant ""([^""]+)"" enqueues (\d+) jobs?$")]
    public async Task WhenTenantEnqueues(string tenant, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await context.EnqueueTicketAsync(tenant);
        }

        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the job of tenant ""([^""]+)"" calls the provider in the current minute$")]
    public async Task ThenTheJobOfTenantCalls(string tenant)
    {
        context.Clock.GetUtcNow().ShouldBeLessThan(NextMinute(CronlynTestContext.DefaultStart));
        (await context.GetJobOrThrowAsync(context.LastJobId!.Value)).State.ShouldBe(JobState.Succeeded);
        var calls = Client.Calls;
        calls.Count.ShouldBe(2);
        calls[^1].Messages[^1].Text.ShouldContain($"from tenant {tenant}:", Case.Sensitive);
    }

    // ------------------------------------------------------------------ token budget

    [Given(@"^""([^""]+)"" has a budget of (\d+) tokens per execution$")]
    public void GivenATokenBudget(string name, int budget)
    {
        name.ShouldBe(CronlynTestContext.SummarizeTicketJobName);
        context.RegisterSummarizeTicket(job => job.TokenBudget = budget);
    }

    [Given(@"^the execution's calls have used (\d+) tokens$")]
    public void GivenTheExecutionHasUsed(int tokens)
        => context.EnsureDefaultChatClient().Then((_, _) => ScriptedChatClient.Respond("not json", tokens / 2, tokens - tokens / 2));

    [When(@"^the job makes another call$")]
    public async Task WhenTheJobMakesAnotherCall()
    {
        Client.Then((_, _) => ScriptedChatClient.Respond(CronlynTestContext.ValidSummaryJson));
        await context.EnqueueTicketAsync();
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the call's MaxOutputTokens is (\d+)$")]
    public async Task ThenMaxOutputTokensIs(int tokens)
    {
        (await SettledJobAsync()).State.ShouldBe(JobState.Succeeded);
        var calls = Client.Calls;
        calls.Count.ShouldBe(2);
        (calls[1].Options?.MaxOutputTokens).ShouldBe(tokens);
    }

    [When(@"^the tokens used by this execution reach (\d+)$")]
    public async Task WhenTheTokensReach(int tokens)
    {
        Client.Default = (_, _) => ScriptedChatClient.Respond("not json", tokens / 2, tokens - tokens / 2);
        await context.EnqueueTicketAsync();
        await context.RunPendingAsync();
    }

    [Then(@"^no further provider call is made for this execution$")]
    public void ThenNoFurtherCall() => Client.Calls.ShouldHaveSingleItem();

    // ------------------------------------------------------------------ daily cost limit

    [Given(@"^a cost limit of ([\d.]+) EUR per UTC day for the queue ""([^""]+)""$")]
    public void GivenACostLimit(string limit, string queue)
    {
        context.RegisterSummarizeTicket(job => job.Queue = queue);
        context.CronlynConfiguration.Add(cronlyn => cronlyn.Queues = ["default", queue]);
        context.ServiceConfiguration.Add(services => services.AddSingleton<ILoggerProvider>(_logs));
        context.ConfigureAI(ai => ai.CostLimit(queue, perUtcDay: decimal.Parse(limit, CultureInfo.InvariantCulture), currency: "EUR"));
    }

    [Given(@"^the prices of each model are configured$")]
    public void GivenThePricesAreConfigured()
        => context.ConfigureAI(ai =>
        {
            foreach (var model in ai.Models.Values)
            {
                model.Price = new ModelPrice(InputPerMillionTokens: 2.50m, OutputPerMillionTokens: 10m, Currency: "EUR");
            }
        });

    [When(@"^the estimated cost of today's calls in the queue ""([^""]+)"" reaches (\d+) EUR$")]
    public async Task WhenTheCostReaches(string queue, int amount)
    {
        // 4M input tokens at 2.50 EUR and 4M output tokens at 10 EUR per million: 50 EUR.
        amount.ShouldBe(50);
        Client.Then((_, _) => ScriptedChatClient.Respond(CronlynTestContext.ValidSummaryJson, 4_000_000, 4_000_000));
        var id = await context.EnqueueTicketAsync();
        await context.WaitUntilIdleAsync();
        var job = await context.GetJobOrThrowAsync(id);
        (job.State, job.Queue).ShouldBe((JobState.Succeeded, queue));
    }

    [Then(@"^jobs in the queue ""([^""]+)"" that have not started wait until the next UTC day$")]
    public async Task ThenJobsWaitUntilTheNextDay(string queue)
    {
        var tomorrow = new DateTimeOffset(context.Clock.GetUtcNow().UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var waiting = await context.EnqueueTicketAsync();
        await context.WaitUntilIdleAsync();
        var job = await context.GetJobOrThrowAsync(waiting);
        (job.State, job.Queue, job.DueAt).ShouldBe((JobState.Scheduled, queue, tomorrow));
        Client.Calls.ShouldHaveSingleItem();

        await context.AdvanceToAsync(tomorrow);
        (await context.GetJobOrThrowAsync(waiting)).State.ShouldBe(JobState.Succeeded);
        Client.Calls.Count.ShouldBe(2);
    }

    private readonly List<JobId> _concurrent = [];
    private int _outputTokens;

    [Given(@"^each call may produce (\d+) output tokens and uses them all, for ([\d.]+) EUR$")]
    public void GivenEachCallUsesItsOutputBudget(int tokens, decimal cost)
    {
        (tokens * 10m / 1_000_000m).ShouldBe(cost); // 10 EUR per million output tokens
        _outputTokens = tokens;
        context.RegisterSummarizeTicket(job => job.TokenBudget = tokens); // the call's MaxOutputTokens, so its reserved estimate
    }

    /// <summary>
    /// The provider holds every call until each job has either called it or been throttled, so all the calls are in flight at once: a
    /// limit checked before the call and charged after it would let all 10 through.
    /// </summary>
    [When(@"^(\d+) jobs in the queue ""([^""]+)"" call the model at the same time$")]
    public async Task WhenJobsCallTheModelAtTheSameTime(int count, string queue)
    {
        using var gate = new ManualResetEventSlim();
        Client.Default = (_, _) =>
        {
            context.Clock.Pulse(); // the call is recorded: the wait below checks again
            gate.Wait(TimeSpan.FromSeconds(30));
            return ScriptedChatClient.Respond(CronlynTestContext.ValidSummaryJson, 0, _outputTokens);
        };
        context.CronlynConfiguration.Add(cronlyn => cronlyn.Node.Workers = count);
        for (var i = 0; i < count; i++)
        {
            _concurrent.Add(await context.EnqueueTicketAsync());
        }

        await context.UntilAsync(async () => Client.Calls.Count + (await WaitingAsync()).Count == count,
            "every job has called the provider or been throttled");
        gate.Set();
        await context.WaitUntilIdleAsync();
        (await context.GetJobOrThrowAsync(_concurrent[0])).Queue.ShouldBe(queue);
    }

    [Then(@"^(\d+) calls are made, ([\d.]+) EUR in all: the limit is exceeded by less than one call's estimate$")]
    public async Task ThenCallsAreMade(int calls, decimal total)
    {
        Client.Calls.Count.ShouldBe(calls);
        (calls * _outputTokens * 10m / 1_000_000m).ShouldBe(total);
        total.ShouldBeLessThan(1m + (_outputTokens * 10m / 1_000_000m));
        var succeeded = 0;
        foreach (var id in _concurrent)
        {
            succeeded += (await context.GetJobOrThrowAsync(id)).State == JobState.Succeeded ? 1 : 0;
        }

        succeeded.ShouldBe(calls);
    }

    [Then(@"^the (\d+) other jobs wait until the next UTC day$")]
    public async Task ThenTheOtherJobsWait(int count) => (await WaitingAsync()).Count.ShouldBe(count);

    private async Task<List<JobId>> WaitingAsync()
    {
        var tomorrow = new DateTimeOffset(context.Clock.GetUtcNow().UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var waiting = new List<JobId>();
        foreach (var id in _concurrent)
        {
            if (await context.GetJobOrThrowAsync(id) is { State: JobState.Scheduled } job && job.DueAt == tomorrow)
            {
                waiting.Add(id);
            }
        }

        return waiting;
    }

    [Then(@"^a ""([^""]+)"" event is logged at warning level$")]
    public void ThenAnEventIsLogged(string eventName)
        => _logs.Entries.Where(e => e.EventId.Name == eventName && e.Level == LogLevel.Warning).ShouldHaveSingleItem();

    // ------------------------------------------------------------------ model fallback

    [Given(@"^the model alias ""([^""]+)"" falls back to ""([^""]+)""$")]
    public void GivenTheModelFallsBack(string alias, string fallback)
    {
        context.RegisterSummarizeTicket(job => job.Retry = RetryPolicy.Exponential(5, TimeSpan.FromSeconds(1)));
        var backup = new ScriptedChatClient { Default = (_, _) => ScriptedChatClient.Respond(CronlynTestContext.ValidSummaryJson, model: "backup-model") };
        BackupClient = backup;
        context.ServiceConfiguration.Add(services => services.AddKeyedChatClient(fallback, backup));
        context.ConfigureAI(ai =>
        {
            ai.Models[alias].FallbackTo = fallback;
            ai.AddModel(fallback, chatClientKey: fallback);
        });
    }

    private ScriptedChatClient? BackupClient { get; set; }

    [When(@"^the primary provider is unavailable for (\d+) consecutive attempts$")]
    public async Task WhenThePrimaryIsUnavailable(int attempts)
    {
        Client.Default = (_, _) => throw ProviderErrors.Unavailable();
        await context.EnqueueTicketAsync();
        await context.RunPendingAsync();
        Client.Calls.Count.ShouldBe(attempts);
    }

    [Then(@"^the next attempt runs with the ""([^""]+)"" model$")]
    public async Task ThenTheNextAttemptRunsWith(string alias)
    {
        (await SettledJobAsync()).State.ShouldBe(JobState.Succeeded);
        BackupClient!.Calls.ShouldHaveSingleItem();
        var attempt = (await AttemptsAsync())[^1];
        attempt.Number.ShouldBe(4);
        attempt.Metadata["llm.alias"].ShouldBe(alias);
        attempt.Metadata["llm.model"].ShouldBe("backup-model");
    }

    [Then(@"^the fallback is recorded on the execution$")]
    public async Task ThenTheFallbackIsRecorded()
    {
        var attempts = await AttemptsAsync();
        attempts[^1].Metadata["llm.fallback"].ShouldBe("default -> backup");
        foreach (var a in attempts.Take(3))
        {
            a.Metadata.ShouldNotContainKey("llm.fallback");
        }
    }

    // ------------------------------------------------------------------ no double billing

    [Given(@"^""([^""]+)"" fails after the model's output arrives$")]
    public void GivenFailsAfterTheModelOutputArrives(string name)
    {
        name.ShouldBe(CronlynTestContext.SummarizeTicketJobName);
        context.RegisterSummarizeTicket(job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.FromSeconds(1)));
        context.LlmHooks.FailHandleOutput(1);
    }

    [When(@"^the job fails before it completes$")]
    public async Task WhenTheJobFailsBeforeItCompletes()
    {
        await context.EnqueueTicketAsync();
        await context.WaitUntilIdleAsync();
        var attempt = (await AttemptsAsync()).ShouldHaveSingleItem();
        attempt.Outcome.ShouldBe(AttemptOutcome.Failed);
        context.LlmHooks.Outputs.ShouldHaveSingleItem();
    }

    [When(@"^the job is retried$")]
    public Task WhenTheJobIsRetried() => context.RunPendingAsync();

    [Then(@"^the stored output is reused$")]
    public async Task ThenTheStoredOutputIsReused()
    {
        (await SettledJobAsync()).State.ShouldBe(JobState.Succeeded);
        context.LlmHooks.Outputs.Count.ShouldBe(2);
        foreach (var o in context.LlmHooks.Outputs)
        {
            o.Title.ShouldBe("Refund not received");
        }
    }

    [Then(@"^the provider is not called again$")]
    public void ThenTheProviderIsNotCalledAgain() => Client.Calls.ShouldHaveSingleItem();

    // ------------------------------------------------------------------ tracing

    [When(@"^an LLM job runs$")]
    public async Task WhenAnLlmJobRuns()
    {
        context.RegisterSummarizeTicket();
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CronlynTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _activities.Enqueue,
        };
        ActivitySource.AddActivityListener(_listener);
        await context.EnqueueTicketAsync();
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the span includes the model name, input tokens and output tokens$")]
    public void ThenTheSpanIncludesUsage()
    {
        var span = LlmSpan(context.LastJobId!.Value);
        span.GetTagItem("gen_ai.request.model").ShouldBe("default");
        span.GetTagItem("gen_ai.response.model").ShouldBe("fake-model");
        Convert.ToInt64(span.GetTagItem("gen_ai.usage.input_tokens"), System.Globalization.CultureInfo.InvariantCulture).ShouldBe(10L);
        Convert.ToInt64(span.GetTagItem("gen_ai.usage.output_tokens"), System.Globalization.CultureInfo.InvariantCulture).ShouldBe(10L);
    }

    [Then(@"^the span is named ""([^""]+)"", with ""gen_ai\.operation\.name"" ""([^""]+)"" and the job id in ""cronlyn\.job\.id""$")]
    public void ThenTheSpanIsNamed(string name, string operation)
    {
        var span = LlmSpan(context.LastJobId!.Value);
        span.OperationName.ShouldBe(name);
        span.GetTagItem("gen_ai.operation.name").ShouldBe(operation);
        span.GetTagItem("cronlyn.job.id").ShouldBe(context.LastJobId.Value.ToString());
    }

    [Then(@"^prompt and response content are not recorded unless RecordContent is enabled$")]
    public async Task ThenContentIsNotRecordedByDefault()
    {
        var span = LlmSpan(context.LastJobId!.Value);
        span.GetTagItem("gen_ai.input.messages").ShouldBeNull();
        span.GetTagItem("gen_ai.output.messages").ShouldBeNull();

        context.ConfigureAI(ai => ai.RecordContent = true);
        await context.RestartAsync();
        var id = await context.EnqueueTicketAsync();
        await context.WaitUntilIdleAsync();
        var recorded = LlmSpan(id);
        ((string)recorded.GetTagItem("gen_ai.input.messages")!).ShouldContain("my refund has not arrived", Case.Sensitive);
        ((string)recorded.GetTagItem("gen_ai.output.messages")!).ShouldContain("Refund not received", Case.Sensitive);
    }

    // ------------------------------------------------------------------ jobs as tools

    [Given(@"^""([^""]+)"" is allow-listed as a tool$")]
    public void GivenAllowListedAsTool(string name)
    {
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddJob<GenerateReportJob, ReportPayload>(
            name, job => job.AllowAsTool("Generates the monthly sales report for a region")));
        _asAIFunction = () => context.Scheduler.AsAIFunction<GenerateReportJob>();
    }

    [Given(@"^""([^""]+)"" is not allow-listed as a tool$")]
    public void GivenNotAllowListedAsTool(string name)
    {
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddJob<ChargeOrderJob, OrderPayload>(name));
        _asAIFunction = () => context.Scheduler.AsAIFunction<ChargeOrderJob>();
    }

    [When(@"^I call AsAIFunction\(\) on it$")]
    public async Task WhenICallAsAIFunction()
    {
        await context.EnsureStartedAsync();
        try
        {
            context.LastResult = _asAIFunction!();
        }
        catch (CronlynException exception)
        {
            context.LastException = exception;
        }
    }

    [Then(@"^it fails with code ""([^""]+)""$")]
    public void ThenItFailsWithCode(string code)
        => context.LastException.ShouldBeOfType<CronlynException>().Code.ShouldBe(code);

    [Then(@"^I get an AIFunction whose JSON schema matches the job payload$")]
    public void ThenTheSchemaMatchesThePayload()
    {
        var function = context.ResultAs<AIFunction>();
        function.Name.ShouldBe("generate-report");
        function.Description.ShouldBe("Generates the monthly sales report for a region");
        var expected = AIJsonUtilities.CreateJsonSchema(typeof(ReportPayload), serializerOptions: JsonSerializerOptions.Web);
        JsonElement.DeepEquals(expected, function.JsonSchema).ShouldBeTrue(function.JsonSchema.GetRawText());
        function.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ShouldBe(["region", "year", "month"]);
    }

    [Then(@"^calling the function enqueues the job and returns its id$")]
    public async Task ThenCallingTheFunctionEnqueues()
    {
        var function = context.ResultAs<AIFunction>();
        var result = await function.InvokeAsync(new AIFunctionArguments { ["region"] = "EMEA", ["year"] = 2026, ["month"] = 11 });
        var job = await context.GetJobOrThrowAsync(JobId.Parse(result.ShouldBeOfType<string>(), CultureInfo.InvariantCulture));
        job.JobName.ShouldBe("generate-report");
        JsonSerializer.Deserialize<ReportPayload>(job.Payload!, JsonSerializerOptions.Web).ShouldBe(new ReportPayload("EMEA", 2026, 11));
    }

    // ------------------------------------------------------------------ helpers

    [AfterScenario]
    public void DisposeListener() => _listener?.Dispose();

    private async Task UseTokensAsync(string tenant, int tokens)
    {
        context.EnsureDefaultChatClient().Then((_, _) => ScriptedChatClient.Respond(CronlynTestContext.ValidSummaryJson, tokens / 2, tokens - tokens / 2));
        var id = await context.EnqueueTicketAsync(tenant);
        await context.WaitUntilIdleAsync();
        (await context.GetJobOrThrowAsync(id)).State.ShouldBe(JobState.Succeeded);
    }

    private DateTimeOffset NextMinute() => NextMinute(context.Clock.GetUtcNow());

    private static DateTimeOffset NextMinute(DateTimeOffset now) => new(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMinute + TimeSpan.TicksPerMinute, TimeSpan.Zero);

    private async Task<JobExecution> SettledJobAsync()
    {
        await context.WaitUntilIdleAsync();
        return await context.GetJobOrThrowAsync(context.LastJobId ?? throw new InvalidOperationException("No job in this scenario."));
    }

    private async Task<IReadOnlyList<JobAttempt>> AttemptsAsync()
        => await context.JobStorage.GetAttemptsAsync(context.LastJobId ?? throw new InvalidOperationException("No job in this scenario."));

    private Activity LlmSpan(JobId id) => _activities.Where(a => a.OperationName.StartsWith("chat ", StringComparison.Ordinal) && (string?)a.GetTagItem("cronlyn.job.id") == id.ToString()).ShouldHaveSingleItem();
}
