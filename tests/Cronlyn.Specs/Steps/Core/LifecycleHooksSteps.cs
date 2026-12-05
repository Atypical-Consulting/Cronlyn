using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>
/// CORE: LifecycleHooks.feature, enqueue filters and job event handlers. Events are handed to the handlers on a background loop that the
/// test context's idle wait does not drain: a Then step about events drains it first (<see cref="SettleAsync"/>).
/// </summary>
[Binding]
public sealed class LifecycleHooksSteps(CronlynTestContext context, LifecycleProbe probe)
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _firstEventHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private JobExecution? _occurrence;
    private bool _probeRegistered;

    // ------------------------------------------------------------ enqueue filters

    [Given(@"^an enqueue filter that copies the current correlation id into the tag ""([^""]+)""$")]
    public void GivenAFilterCopyingTheCorrelationId(string tag)
        => AddFilter(job =>
        {
            if (probe.CorrelationId.Value is { } id)
            {
                job.SetTag(tag, id);
            }
        });

    [Given(@"^a middleware that reads the tag ""([^""]+)"" from the job context$")]
    public void GivenAMiddlewareReadingTheTag(string tag)
    {
        RegisterProbe();
        probe.MiddlewareTag = tag;
        context.CronlynConfiguration.Add(c => c.UseMiddleware<TagReadingMiddleware>());
    }

    [When(@"^""([^""]+)"" is enqueued while the current correlation id is ""([^""]+)""$")]
    public async Task WhenEnqueuedWithACorrelationId(string name, string correlationId)
    {
        context.EnsureJobRegistered(name);
        await context.EnsureStartedAsync(); // before the ambient value is set, so the nodes' loops do not capture it
        probe.CorrelationId.Value = correlationId;
        await context.EnqueueAsync(name);
        probe.CorrelationId.Value = null;
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the middleware reads ""([^""]+)"" when the job runs$")]
    public void ThenTheMiddlewareReads(string value) => probe.MiddlewareReads.ShouldBe([value]);

    [Given(@"^an enqueue filter that sets the tenant from the current request's tenant$")]
    public void GivenAFilterSettingTheTenant() => AddFilter(job => job.Tenant = probe.Tenant.Value);

    [When(@"^""([^""]+)"" is enqueued during a request for tenant ""([^""]+)""$")]
    public async Task WhenEnqueuedDuringARequest(string name, string tenant)
    {
        context.EnsureJobRegistered(name);
        await context.EnsureStartedAsync();
        probe.Tenant.Value = tenant;
        await context.EnqueueAsync(name);
        probe.Tenant.Value = null;
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the stored job's tenant is ""([^""]+)""$")]
    public async Task ThenTheStoredJobsTenantIs(string tenant)
        => (await TagsSteps.LatestJobAsync(context)).Tenant.ShouldBe(tenant);

    [Given(@"^an enqueue filter that counts its calls$")]
    public void GivenACountingFilter() => AddFilter(_ => { });

    [When(@"^""([^""]+)"" is enqueued again with idempotency key ""([^""]+)""$")]
    public async Task WhenEnqueuedAgainWithKey(string name, string key)
    {
        context.LastResult = await context.EnqueueAsync(name, options: new EnqueueOptions { IdempotencyKey = key });
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the enqueue filter was called (\d+) times$")]
    public void ThenTheFilterWasCalled(int times) => probe.FilterCalls.ShouldBe(times);

    [Given(@"^an enqueue filter that sets the tag ""([^""]+)"" = ""([^""]*)""$")]
    public void GivenAFilterSettingATag(string key, string value) => AddFilter(job => job.SetTag(key, value));

    [Given(@"^an enqueue filter that throws an InvalidOperationException ""([^""]+)"" for ""([^""]+)""$")]
    public void GivenAVetoingFilter(string message, string name)
        => AddFilter(job =>
        {
            if (job.JobName == name)
            {
                throw new InvalidOperationException(message);
            }
        });

    /// <summary>The shared "is enqueued" step, for the scenarios where the call is expected to throw: the exception is kept for the Then steps.</summary>
    [When(@"^""([^""]+)"" is enqueued$")]
    [Scope(Scenario = "Refuse an invalid tag from an enqueue filter")]
    [Scope(Scenario = "Veto a job at enqueue time")]
    public async Task WhenEnqueuedExpectingAFailure(string name)
        => context.LastException = await Should.ThrowAsync<Exception>(() => context.EnqueueAsync(name));

    [Then(@"^the call throws an? (\w+) ""([^""]+)""$")]
    public void ThenTheCallThrows(string type, string message)
    {
        var exception = context.LastException.ShouldNotBeNull();
        (exception.GetType().Name, exception.Message).ShouldBe((type, message));
    }

    [Then(@"^""([^""]+)"" has exactly (\d+) execution for the (\d\d:\d\d) occurrence$")]
    public async Task ThenHasExactlyOneExecutionForTheOccurrence(string name, int count, string time)
    {
        var at = TimeSpan.Parse(time, CultureInfo.InvariantCulture);
        var executions = (await context.Scheduler.GetExecutionsAsync(name)).Where(j => j.DueAt.UtcDateTime.TimeOfDay == at).ToList();
        executions.Count.ShouldBe(count);
        _occurrence = executions[0];
    }

    [Then(@"^that execution is ""(\w+)"" with ""([^""]+)"" = ""([^""]+)"" in its metadata$")]
    public void ThenThatExecutionIs(string state, string key, string value)
    {
        var job = _occurrence.ShouldNotBeNull();
        job.State.ToString().ShouldBe(state);
        job.Metadata.ShouldContainKeyAndValue(key, value);
    }

    // ------------------------------------------------------------ event handlers

    [Given(@"^an event handler is registered$")]
    public void GivenAnEventHandler()
    {
        CaptureLogs();
        AddHandler<RecordingEventHandler>();
    }

    [Given(@"^""([^""]+)"" has a retry policy of (\d+) attempts?$")]
    public void GivenARetryPolicy(string name, int attempts)
        => context.RegisterJob(name, job => job.Retry = RetryPolicy.Exponential(attempts, TimeSpan.FromSeconds(1)));

    [Given(@"^""([^""]+)"" has a timeout of (\d+) seconds and a retry policy of (\d+) attempts?$")]
    public void GivenATimeoutAndARetryPolicy(string name, int seconds, int attempts)
    {
        context.RegisterJob(name, job =>
        {
            job.Timeout = TimeSpan.FromSeconds(seconds);
            job.Retry = RetryPolicy.Exponential(attempts, TimeSpan.FromSeconds(1));
        });
        context.Runs.SetBehaviour(name, run => run.BlockUntilCancelled());
    }

    [Given(@"^""([^""]+)"" is scheduled in (\d+) (second|minute|hour|day)s?$")]
    public async Task GivenIsScheduledIn(string name, int amount, string unit)
    {
        context.EnsureJobRegistered(name);
        await context.EnsureStartedAsync();
        context.LastJobId = await context.Scheduler.ScheduleAsync(name, null, context.Clock.GetUtcNow() + CronlynTestContext.ParseDuration(amount, unit));
        await context.WaitUntilIdleAsync();
    }

    [Given(@"^""([^""]+)"" is enqueued in the queue ""([^""]+)"" with a time-to-live of (\d+) minutes$")]
    public async Task GivenEnqueuedWithATimeToLive(string name, string queue, int minutes)
    {
        await context.EnqueueAsync(name, options: new EnqueueOptions { Queue = queue, TimeToLive = TimeSpan.FromMinutes(minutes) });
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the (event|second) handler receives, in this order: (.+)$")]
    public async Task ThenTheHandlerReceivesInOrder(string handler, string kinds)
    {
        await SettleAsync();
        var events = handler == "event" ? probe.Events : probe.SecondHandlerEvents;
        events.Select(e => e.Kind.ToString()).ShouldBe(Quoted(kinds));
    }

    [Then(@"^both events carry the job id, the job name ""([^""]+)"", the queue ""([^""]+)"" and attempt (\d+)$")]
    public void ThenBothEventsCarry(string name, string queue, int attempt)
    {
        probe.Events.Count.ShouldBe(2);
        probe.Events.ShouldAllBe(e => e.JobId == context.LastJobId && e.JobName == name && e.Queue == queue && e.Attempt == attempt);
    }

    [Then(@"^the ""(\w+)"" event carries attempt (\d+), the outcome ""(\w+)"", the exception type ""([^""]+)"" and (the next attempt at \S+|no next attempt)$")]
    public void ThenTheEventCarriesTheFailure(string kind, int attempt, string outcome, string exceptionType, string next)
    {
        var jobEvent = Single(kind);
        DateTimeOffset? nextAttempt = next == "no next attempt" ? null : CronlynTestContext.ParseTime(next.Split(' ')[^1]);
        (jobEvent.Attempt, jobEvent.Outcome.ToString(), jobEvent.ExceptionType, jobEvent.NextAttemptAt).ShouldBe((attempt, outcome, exceptionType, nextAttempt));
    }

    [Then(@"^the ""(\w+)"" event carries ((?:attempt \d+ and )?)the outcome ""(\w+)""$")]
    public void ThenTheEventCarriesTheOutcome(string kind, string attemptPart, string outcome)
    {
        var jobEvent = Single(kind);
        jobEvent.Outcome.ToString().ShouldBe(outcome);
        if (attemptPart.Length > 0)
        {
            jobEvent.Attempt.ShouldBe(int.Parse(attemptPart.Split(' ')[1], CultureInfo.InvariantCulture));
        }
    }

    [Then(@"^the event handler receives ""(\w+)"" with attempt (\d+) and the outcome ""(\w+)""$")]
    public async Task ThenTheHandlerReceivesWithAttempt(string kind, int attempt, string outcome)
    {
        await SettleAsync();
        var jobEvent = Single(kind);
        (jobEvent.Attempt, jobEvent.Outcome.ToString()).ShouldBe((attempt, outcome));
    }

    [Then(@"^the ""DeadLettered"" event's exception message replaces the password with ""([^""]+)""$")]
    public async Task ThenTheExceptionMessageIsRedacted(string replacement)
    {
        await SettleAsync();
        var message = Single(nameof(JobEventKind.DeadLettered)).ExceptionMessage.ShouldNotBeNull();
        message.ShouldContain($"Password={replacement};");
        message.ShouldNotContain("Hunter2-span-secret"); // the password ObservabilitySteps puts in the exception
    }

    [Then(@"^the event handler receives exactly one event, ""(\w+)"", (with attempt \d+|for ""[^""]+"")$")]
    public async Task ThenTheHandlerReceivesExactlyOneEvent(string kind, string detail)
    {
        await SettleAsync();
        var jobEvent = probe.Events.ShouldHaveSingleItem();
        jobEvent.Kind.ToString().ShouldBe(kind);
        if (detail.StartsWith("with attempt ", StringComparison.Ordinal))
        {
            jobEvent.Attempt.ShouldBe(int.Parse(detail.Split(' ')[^1], CultureInfo.InvariantCulture));
        }
        else
        {
            jobEvent.JobName.ShouldBe(detail.Split('"')[1]);
        }
    }

    /// <summary>The storage is down: drains the events only, since the node is not idle until it records the outcome.</summary>
    [Then(@"^the event handler has received ""(\w+)"" but not ""(\w+)"" for ""([^""]+)""$")]
    public async Task ThenTheHandlerHasReceivedButNot(string received, string missing, string name)
    {
        await DrainEventsAsync();
        var kinds = probe.Events.Where(e => e.JobName == name).Select(e => e.Kind.ToString()).ToList();
        kinds.ShouldContain(received);
        kinds.ShouldNotContain(missing);
    }

    /// <summary>The storage is back: moves the clock to the node's next try to record the outcome (its backoff is at most 30 seconds).</summary>
    [Then(@"^the event handler receives ""(\w+)"" for ""([^""]+)"" exactly once$")]
    public async Task ThenTheHandlerReceivesExactlyOnce(string kind, string name)
    {
        // The node arms its retry on the clock once its failed call returns, which can be after the outage step returned: wait for it,
        // or the clock would move before the retry is armed and the idle wait would hang on it.
        await context.UntilAsync(
            () => Task.FromResult(probe.Logs.Entries.Any(e => e.EventName == "OutcomeNotRecorded")), "the node arms its retry to record the outcome");
        for (var second = 0; second < 30 && (await context.JobStorage.GetJobAsync(context.LastJobId!.Value))?.State != JobState.Succeeded; second++)
        {
            context.Clock.Advance(TimeSpan.FromSeconds(1));
            await context.WaitUntilIdleAsync();
        }

        await DrainEventsAsync();
        probe.Events.Count(e => e.JobName == name && e.Kind.ToString() == kind).ShouldBe(1);
    }

    [Given(@"^two event handlers are registered, the first throwing on every event$")]
    public void GivenTwoHandlersTheFirstThrowing()
    {
        CaptureLogs();
        AddHandler<ThrowingEventHandler>();
        context.CronlynConfiguration.Add(c => c.AddEventHandler<SecondEventHandler>());
    }

    [Then(@"^Cronlyn logs the warning ""(\w+)"" (\d+) times, naming the first handler$")]
    public async Task ThenCronlynLogsTheWarningNamingTheHandler(string eventName, int times)
    {
        await DrainEventsAsync();
        var warnings = Warnings(eventName);
        warnings.Count.ShouldBe(times);
        warnings.ShouldAllBe(w => w.Message.Contains(typeof(ThrowingEventHandler).FullName!, StringComparison.Ordinal));
    }

    [Given(@"^an event handler that records the instance of a scoped service it receives$")]
    public void GivenAScopeRecordingHandler()
    {
        context.ServiceConfiguration.Add(s => s.AddScoped<ScopedProbe>());
        AddHandler<ScopeRecordingHandler>();
    }

    [Then(@"^the handler saw (\d+) different instances of the scoped service$")]
    public async Task ThenTheHandlerSawInstances(int count)
    {
        await SettleAsync();
        probe.ScopedInstances.Count.ShouldBe(count);
        probe.ScopedInstances.Distinct().Count().ShouldBe(count);
    }

    [Given(@"^an event handler that blocks on the first event it receives until the test releases it$")]
    public void GivenABlockingHandler()
    {
        CaptureLogs();
        AddHandler<RecordingEventHandler>();
        probe.BeforeRecording = (_, number) =>
        {
            if (number != 1)
            {
                return Task.CompletedTask;
            }

            _firstEventHeld.TrySetResult();
            return _release.Task.WaitAsync(context.Runs.ScenarioEnd);
        };
    }

    /// <summary>
    /// Runs one job, whose first event the handler holds, then more jobs (two events each) until <paramref name="count"/> events were raised
    /// after the held one: they wait for the handler or are dropped.
    /// </summary>
    [When(@"^jobs of ""([^""]+)"" run until (\d+) more events have been raised$")]
    public async Task WhenJobsRunUntilEventsWereRaised(string name, int count)
    {
        await context.EnqueueAsync(name);
        await context.WaitUntilIdleAsync();
        await _firstEventHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // In batches, so each idle wait stays well within its timeout when the machine is busy.
        var events = context.FirstNode.Engine.Events;
        while (events.Waiting + events.Dropped < count)
        {
            for (var jobs = Math.Min((count - events.Waiting - (int)events.Dropped + 1) / 2, 500); jobs > 0; jobs--)
            {
                await context.Scheduler.EnqueueAsync(name);
            }

            await context.WaitUntilIdleAsync();
        }
    }

    [Then(@"^(\d+) events wait for the handler and (\d+) are dropped$")]
    public void ThenEventsWaitAndAreDropped(int waiting, int dropped)
    {
        var events = context.FirstNode.Engine.Events;
        (events.Waiting, events.Dropped).ShouldBe((waiting, (long)dropped));
    }

    [Then(@"^Cronlyn logs the warning ""(\w+)"" once, with the count (\d+)$")]
    public async Task ThenCronlynLogsTheWarningOnce(string eventName, int count)
    {
        _release.TrySetResult();
        await DrainEventsAsync();
        var warning = Warnings(eventName).ShouldHaveSingleItem();
        Convert.ToInt64(warning.Values["Count"], CultureInfo.InvariantCulture).ShouldBe(count);
    }

    [Then(@"^every job of ""([^""]+)"" is ""(\w+)""$")]
    public async Task ThenEveryJobIs(string name, string state)
    {
        var jobs = await context.Scheduler.GetExecutionsAsync(name);
        jobs.ShouldNotBeEmpty();
        jobs.ShouldAllBe(j => j.State.ToString() == state);
    }

    /// <summary>A real 100 ms delay: what the scenario checks is that WaitUntilIdleAsync waits for a handler that yields its thread.</summary>
    [Given(@"^an event handler that yields the thread for (\d+) milliseconds before recording each event$")]
    public void GivenAYieldingHandler(int milliseconds)
    {
        AddHandler<RecordingEventHandler>();
        probe.BeforeRecording = (_, _) => Task.Delay(milliseconds);
    }

    [When(@"^I call WaitUntilIdleAsync$")]
    public async Task WhenICallWaitUntilIdleAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await context.Scheduler.WaitUntilIdleAsync(timeout.Token);
    }

    [Then(@"^the event handler has already recorded (\d+) events$")]
    public void ThenTheHandlerHasAlreadyRecorded(int count) => probe.Events.Count.ShouldBe(count);

    // ------------------------------------------------------------ helpers

    private void RegisterProbe()
    {
        if (!_probeRegistered)
        {
            _probeRegistered = true;
            context.ServiceConfiguration.Add(s => s.AddSingleton(probe));
        }
    }

    private void AddFilter(Action<EnqueueContext> onEnqueue)
    {
        RegisterProbe();
        probe.OnEnqueue = onEnqueue;
        context.CronlynConfiguration.Add(c => c.AddEnqueueFilter<TestEnqueueFilter>());
    }

    private void AddHandler<THandler>() where THandler : class, IJobEventHandler
    {
        RegisterProbe();
        context.CronlynConfiguration.Add(c => c.AddEventHandler<THandler>());
    }

    private void CaptureLogs() => context.ServiceConfiguration.Add(s => s.AddSingleton<ILoggerProvider>(probe.Logs));

    private List<LoggedEvent> Warnings(string eventName)
        => [.. probe.Logs.Entries.Where(e => e.EventName == eventName && e.Level == LogLevel.Warning)];

    private JobEvent Single(string kind) => probe.Events.Where(e => e.Kind.ToString() == kind).ShouldHaveSingleItem();

    /// <summary>Lets retries run (moving the clock through scheduled jobs), then drains the events.</summary>
    private async Task SettleAsync()
    {
        await context.RunPendingAsync();
        await DrainEventsAsync();
    }

    private async Task DrainEventsAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var node in context.Nodes)
        {
            await node.Engine.Events.WaitUntilIdleAsync(timeout.Token);
        }
    }

    private static string[] Quoted(string list) => [.. list.Split('"').Where((_, i) => i % 2 == 1)];
}
