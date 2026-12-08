using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: ExecutionAndReliability.feature.</summary>
[Binding]
public sealed class ExecutionSteps(CronlynTestContext context, CoreState state, RetryPolicyProbe retryProbe)
{
    private const string BusyJob = "busy-job";

    // ------------------------------------------------------------ retries and dead letter

    [Given(@"^""([^""]+)"" has a retry policy of (\d+) attempts with exponential backoff starting at (\d+) seconds and (\d+)% jitter$")]
    public void GivenARetryPolicy(string name, int attempts, int seconds, int jitter)
        => context.RegisterJob(name, job => job.Retry = RetryPolicy.Exponential(attempts, TimeSpan.FromSeconds(seconds), jitter / 100.0));

    [Given(@"^""([^""]+)"" throws an? (\w+) on every attempt$")]
    public void GivenThrowsOnEveryAttempt(string name, string exception)
    {
        state.ExpectedException = ExceptionType(exception);
        context.Runs.Throw(name, () => CreateException(exception));
    }

    [Given(@"^the retry policy of ""([^""]+)"" marks ValidationException as non-retryable$")]
    public void GivenNonRetryable(string name)
        => context.RegisterJob(name, job => job.Retry = RetryPolicy.Default.DoNotRetry<ValidationException>());

    [Given(@"^""([^""]+)"" has a retry policy of (\d+) attempts with the delays (.+)$")]
    public void GivenARetryPolicyWithDelays(string name, int attempts, string delays)
        => context.RegisterJob(name, job => job.Retry = RetryPolicy.Intervals(attempts, ParseDelays(delays)));

    [When(@"^the code creates a retry policy of (\d+) attempts with the delays (.+)$")]
    public void WhenTheCodeCreatesARetryPolicyWithDelays(int attempts, string delays)
        => context.LastException = Should.Throw<ArgumentOutOfRangeException>(() => RetryPolicy.Intervals(attempts, delays == "none" ? [] : ParseDelays(delays)));

    [Then(@"^the call throws an ArgumentOutOfRangeException naming ""([^""]+)""$")]
    public void ThenTheCallThrowsNaming(string parameter)
        => context.LastException.ShouldBeOfType<ArgumentOutOfRangeException>().ParamName.ShouldBe(parameter);

    [Then(@"^the delays between attempts are exactly ([\d, and]+) seconds$")]
    public async Task ThenTheDelaysAreExactly(string list)
    {
        var expected = list.Replace(" and ", ", ", StringComparison.Ordinal).Split(", ").Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToList();
        await context.RunPendingAsync();
        var attempts = await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value);
        attempts.Zip(attempts.Skip(1), (previous, next) => (next.StartedAt - previous.FinishedAt!.Value).TotalSeconds).ShouldBe(expected);
    }

    [Given(@"^a retry policy provider answers (\d+) attempts with the delays (.+) for ""([^""]+)""$")]
    [When(@"^the provider now answers (\d+) attempts with the delays (.+) for ""([^""]+)""$")]
    public void GivenTheProviderAnswers(int attempts, string delays, string name)
    {
        var policy = RetryPolicy.Intervals(attempts, ParseDelays(delays));
        AnswerRetryPolicy(name, () => policy);
    }

    [Given(@"^a retry policy provider answers nothing for ""([^""]+)""$")]
    public void GivenTheProviderAnswersNothing(string name) => AnswerRetryPolicy(name, () => null);

    [Given(@"^the retry policy provider throws an InvalidOperationException for ""([^""]+)""$")]
    public void GivenTheProviderThrows(string name)
        => AnswerRetryPolicy(name, () => throw new InvalidOperationException("The settings store is unreachable (simulated)."));

    [Given(@"^a retry policy provider records what it is asked for ""([^""]+)"" and answers (\d+) attempts with the delays (.+)$")]
    public void GivenTheProviderRecordsAndAnswers(string name, int attempts, string delays) => GivenTheProviderAnswers(attempts, delays, name);

    [Then(@"^its next attempt is due at (\S+)$")]
    public async Task ThenItsNextAttemptIsDueAt(string time)
    {
        await context.WaitUntilIdleAsync();
        var job = await context.Scheduler.GetJobAsync(context.LastJobId!.Value);
        job!.State.ShouldBe(JobState.Scheduled);
        job.DueAt.ShouldBe(CronlynTestContext.ParseTime(time));
    }

    [Then(@"^the provider was asked (\d+) times, for the attempts ([\d, and]+), each with an? (\w+)$")]
    public async Task ThenTheProviderWasAsked(int times, string attempts, string exception)
    {
        await context.RunPendingAsync();
        var asked = retryProbe.Asked.ToList();
        asked.Count.ShouldBe(times);
        asked.Select(c => c.Attempt).ShouldBe(attempts.Replace(" and ", ", ", StringComparison.Ordinal).Split(", ").Select(a => int.Parse(a, CultureInfo.InvariantCulture)));
        var type = ExceptionType(exception);
        asked.ShouldAllBe(c => c.Exception.GetType() == type && c.RecurringJobName == null);
    }

    [Then(@"^the warning ""(\w+)"" was logged with the job name ""([^""]+)""$")]
    public async Task ThenTheWarningWasLogged(string eventName, string name)
    {
        await context.RunPendingAsync();
        var warnings = retryProbe.Logs.Entries.Where(e => e.EventName == eventName && e.Level == LogLevel.Warning).ToList();
        warnings.ShouldNotBeEmpty();
        warnings.ShouldAllBe(w => (string?)w.Values["JobName"] == name && !w.Message.Contains("simulated", StringComparison.Ordinal));
    }

    private void AnswerRetryPolicy(string name, Func<RetryPolicy?> answer)
    {
        context.EnsureJobRegistered(name);
        retryProbe.Answers[name] = answer;
        if (!retryProbe.Registered)
        {
            retryProbe.Registered = true;
            context.ServiceConfiguration.Add(services => services.AddSingleton(retryProbe).AddSingleton<ILoggerProvider>(retryProbe.Logs));
            context.CronlynConfiguration.Add(cronlyn => cronlyn.AddRetryPolicyProvider<TestRetryPolicyProvider>());
        }
    }

    /// <summary>"1 minute, 5 minutes and 30 minutes", "-1 second".</summary>
    private static TimeSpan[] ParseDelays(string list) => [.. list.Replace(" and ", ", ", StringComparison.Ordinal).Split(", ").Select(item =>
    {
        var parts = item.Split(' ');
        return CronlynTestContext.ParseDuration(int.Parse(parts[0], CultureInfo.InvariantCulture), parts[1].TrimEnd('s'));
    })];

    [When(@"^""([^""]+)"" throws an? (\w+)$")]
    public async Task WhenThrows(string name, string exception)
    {
        state.ExpectedException = ExceptionType(exception);
        context.Runs.Throw(name, () => CreateException(exception));
        await context.EnqueueAsync(name);
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^""([^""]+)"" was attempted (\d+) times?$")]
    public async Task ThenWasAttempted(string name, int times)
    {
        await context.RunPendingAsync();
        var job = await context.FindLatestJobAsync(name) ?? throw new InvalidOperationException($"No '{name}' job.");
        (await context.JobStorage.GetAttemptsAsync(job.Id)).Count.ShouldBe(times);
        context.Runs.Of(name).Count.ShouldBe(times);
    }

    [Then(@"^the delays between attempts are ([\d, and]+) seconds, each within (\d+)% either way$")]
    public async Task ThenTheDelaysAre(string list, int jitter)
    {
        var expected = list.Replace(" and ", ", ", StringComparison.Ordinal).Split(", ").Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToList();
        var attempts = await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value);
        var delays = attempts.Zip(attempts.Skip(1), (previous, next) => (next.StartedAt - previous.FinishedAt!.Value).TotalSeconds).ToList();
        delays.Count.ShouldBe(expected.Count);
        foreach (var (delay, nominal) in delays.Zip(expected))
        {
            delay.ShouldBeInRange(nominal * (1 - jitter / 100.0), nominal * (1 + jitter / 100.0));
        }
    }

    [Then(@"^each attempt is recorded with its exception$")]
    public async Task ThenEachAttemptIsRecordedWithItsException()
    {
        var attempts = await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value);
        attempts.ShouldNotBeEmpty();
        foreach (var a in attempts)
        {
            a.Outcome.ShouldBe(AttemptOutcome.Failed);
            a.ExceptionType.ShouldBe(state.ExpectedException!.FullName);
            a.ExceptionDetails.ShouldNotBeNullOrEmpty();
        }
    }

    [When(@"^I retry ""([^""]+)"" through IJobScheduler$")]
    public async Task WhenIRetry(string name)
    {
        var id = context.LastJobId!.Value;
        var scheduler = (await context.EnsureStartedAsync()).Scheduler;
        (await scheduler.GetJobAsync(id))!.JobName.ShouldBe(name);
        context.LastResult = await scheduler.RetryAsync(id);
        context.ExpectedAudit = ("retry", id.ToString());
    }

    [Then(@"^""([^""]+)"" has a fresh budget of (\d+) attempts$")]
    public async Task ThenHasAFreshBudget(string name, int attempts)
    {
        var job = await context.Scheduler.GetJobAsync(context.LastJobId!.Value);
        job!.RetryBudgetStart.ShouldBe(context.DeadLetteredAttemptCount);

        // It still fails: the replay gets exactly the policy's attempts again before it is dead-lettered once more.
        await context.RunPendingAsync();
        job = await context.Scheduler.GetJobAsync(context.LastJobId!.Value);
        job!.State.ShouldBe(JobState.DeadLettered);
        job.Attempt.ShouldBe(context.DeadLetteredAttemptCount + attempts);
    }

    // ------------------------------------------------------------ idempotency

    [Given(@"^""([^""]+)"" was enqueued with idempotency key ""([^""]+)""$")]
    public async Task GivenEnqueuedWithKey(string name, string key)
    {
        state.FirstJobId = await context.EnqueueAsync(name, options: new EnqueueOptions { IdempotencyKey = key });
        await context.WaitUntilIdleAsync();
    }

    [When(@"^""([^""]+)"" is enqueued again with idempotency key ""([^""]+)"" (\d+) hours later$")]
    public async Task WhenEnqueuedAgainWithKey(string name, string key, int hours)
    {
        context.SetCurrentTime(context.Clock.GetUtcNow().AddHours(hours));
        context.LastResult = await context.EnqueueAsync(name, options: new EnqueueOptions { IdempotencyKey = key });
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^no new job is created$")]
    public async Task ThenNoNewJobIsCreated()
    {
        var job = await context.Scheduler.GetJobAsync(state.FirstJobId);
        (await context.Scheduler.GetExecutionsAsync(job!.JobName)).ShouldHaveSingleItem();
    }

    [Then(@"^the call returns the id of the existing job$")]
    public void ThenTheCallReturnsTheExistingId() => context.ResultAs<JobId>().ShouldBe(state.FirstJobId);

    // ------------------------------------------------------------ timeouts and cancellation

    [Given(@"^""([^""]+)"" has a timeout of (\d+) seconds$")]
    public void GivenATimeout(string name, int seconds)
    {
        context.RegisterJob(name, job => job.Timeout = TimeSpan.FromSeconds(seconds));
        context.Runs.SetBehaviour(name, run => run.BlockUntilCancelled());
    }

    [When(@"^an execution of ""([^""]+)"" is still running after (\d+) seconds$")]
    public async Task WhenStillRunningAfter(string name, int seconds)
    {
        await StartBlockedRunAsync(name);

        // Still running (and not cancelled) one second before the timeout.
        context.Clock.Advance(TimeSpan.FromSeconds(seconds - 1));
        await context.WaitUntilIdleAsync();
        state.Run!.IsRunning.ShouldBeTrue("The execution was stopped before its timeout.");
        state.Run.CancellationToken.IsCancellationRequested.ShouldBeFalse("The execution was stopped before its timeout.");

        context.Clock.Advance(TimeSpan.FromSeconds(1));
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^its CancellationToken is cancelled$")]
    public void ThenItsTokenIsCancelled() => state.Run!.CancellationToken.IsCancellationRequested.ShouldBeTrue();

    [Then(@"^the attempt is recorded as ""([^""]+)""$")]
    public async Task ThenTheAttemptIsRecordedAs(string outcome)
    {
        var attempts = await context.JobStorage.GetAttemptsAsync(state.Run!.JobId);
        attempts.Single(a => a.Number == state.Run.Attempt).Outcome.ShouldBe(Enum.Parse<AttemptOutcome>(outcome));
    }

    [Given(@"^""([^""]+)"" is running$")]
    public async Task GivenIsRunning(string name)
    {
        context.Runs.SetBehaviour(name, run => run.BlockUntilCancelled());
        await StartBlockedRunAsync(name);
    }

    [When(@"^I cancel ""([^""]+)"" through IJobScheduler$")]
    public async Task WhenICancel(string name)
    {
        state.CancelledAt = context.Clock.GetUtcNow();
        await context.Scheduler.CancelAsync(context.LastJobId!.Value);
    }

    [Then(@"^the job's CancellationToken is signalled within 1 second$")]
    public void ThenTheTokenIsSignalledWithinOneSecond()
    {
        // The job runs on the node that took the request, which signals its token before CancelAsync returns: no clock move needed.
        context.Clock.GetUtcNow().ShouldBeLessThanOrEqualTo(state.CancelledAt.AddSeconds(1));
        state.Run!.CancellationToken.IsCancellationRequested.ShouldBeTrue("The token was not signalled within 1 second.");
    }

    // ------------------------------------------------------------ graceful shutdown

    [Given(@"^the host shutdown timeout is (\d+) seconds$")]
    public void GivenTheHostShutdownTimeout(int seconds)
        => context.ServiceConfiguration.Add(services => services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(seconds)));

    [Given(@"^(\d+) jobs are running, one needing (\d+) more seconds and one needing (\d+) more seconds$")]
    public async Task GivenJobsAreRunning(int count, int shortSeconds, int longSeconds)
    {
        count.ShouldBe(2);
        const string name = "long-task";
        context.Runs.SetBehaviour(name, run => run.BlockOn(
            Task.Delay(TimeSpan.FromSeconds(run.Payload!["seconds"]!.GetValue<int>()), context.Clock, run.CancellationToken)));
        state.ShortJobId = await context.EnqueueAsync(name, new JsonObject { ["seconds"] = shortSeconds });
        state.LongJobId = await context.EnqueueAsync(name, new JsonObject { ["seconds"] = longSeconds });
        await context.WaitUntilIdleAsync();
        await context.Runs.WaitForRunAsync(r => r.JobId == state.ShortJobId);
        state.LongRun = await context.Runs.WaitForRunAsync(r => r.JobId == state.LongJobId);
    }

    [When(@"^the host receives a shutdown signal$")]
    public async Task WhenTheHostReceivesAShutdownSignal()
    {
        state.ShutdownStartedAt = context.Clock.GetUtcNow();
        state.StopTask = context.FirstNode.Host.StopAsync();

        // The node arms its grace timer (the host's shutdown timeout, on the fake clock) once it has stopped picking up jobs.
        var grace = context.FirstNode.Host.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;
        await context.Clock.TimerAsync(t => t.Due == grace && t.ArmedAt == state.ShutdownStartedAt, "the node is stopping");
        context.FirstNode.Engine.IsStopping.ShouldBeTrue();
    }

    [Then(@"^no new job is picked up$")]
    public async Task ThenNoNewJobIsPickedUp()
    {
        var id = await context.Scheduler.EnqueueAsync("long-task", System.Text.Json.JsonSerializer.SerializeToElement(new JsonObject { ["seconds"] = 1 }));
        await context.WaitUntilIdleAsync();
        (await context.Scheduler.GetJobAsync(id))!.State.ShouldBe(JobState.Enqueued);
        context.Runs.All.ShouldNotContain(r => r.JobId == id);
    }

    [Then(@"^the job needing (\d+) more seconds ends in state ""([^""]+)""$")]
    public async Task ThenTheShortJobEndsIn(int seconds, string expected)
    {
        context.Clock.Advance(TimeSpan.FromSeconds(seconds));
        var final = Enum.Parse<JobState>(expected);
        await context.UntilAsync(async () => (await context.Scheduler.GetJobAsync(state.ShortJobId))!.State == final, $"the short job is {final}");
    }

    [Then(@"^the job needing (\d+) more seconds has its CancellationToken signalled after (\d+) seconds$")]
    public async Task ThenTheLongJobIsSignalledAfter(int seconds, int after)
    {
        var token = state.LongRun!.CancellationToken;
        using var signalled = token.Register(context.Clock.Pulse);
        context.Clock.SetUtcNow(state.ShutdownStartedAt.AddSeconds(after - 1));
        token.IsCancellationRequested.ShouldBeFalse($"Signalled before {after} seconds.");
        context.Clock.SetUtcNow(state.ShutdownStartedAt.AddSeconds(after));
        await context.UntilAsync(() => Task.FromResult(token.IsCancellationRequested), "the long job's token is signalled");
    }

    [Then(@"^that job is released for another node without counting as a failed attempt$")]
    public async Task ThenThatJobIsReleased()
    {
        await state.StopTask!;
        var job = await context.Scheduler.GetJobAsync(state.LongJobId);
        job!.State.ShouldBe(JobState.Enqueued);
        job.NodeId.ShouldBe(context.FirstNode.Name); // the node of its last attempt, until another node claims it
        var attempt = (await context.JobStorage.GetAttemptsAsync(state.LongJobId)).Single();
        attempt.Outcome.ShouldBe(AttemptOutcome.Released);
        attempt.CountsTowardRetries.ShouldBeFalse();
    }

    // ------------------------------------------------------------ concurrency

    [Given(@"^""([^""]+)"" has a max concurrency of (\d+)$")]
    public void GivenAMaxConcurrency(string name, int limit)
    {
        context.RegisterJob(name, job => job.MaxConcurrency = limit);
        TakesOneMinute(name);
    }

    [When(@"^(\d+) ""([^""]+)"" jobs are enqueued$")]
    public async Task WhenJobsAreEnqueued(int count, string name)
    {
        for (var i = 0; i < count; i++)
        {
            await context.EnqueueAsync(name, new JsonObject { ["index"] = i });
        }

        await RunToCompletionAsync(name, count);
    }

    [Then(@"^no more than (\d+) run at the same time across all nodes$")]
    public void ThenNoMoreThanRunAtTheSameTime(int limit)
    {
        var runs = context.Runs.All.Where(r => r.JobName == "generate-pdf").ToList();
        runs.Count.ShouldBe(10);
        var maxParallel = runs.Max(r => runs.Count(o => o.StartedAt <= r.StartedAt && r.StartedAt < o.EndedAt));
        maxParallel.ShouldBeInRange(1, limit);
        maxParallel.ShouldBe(limit); // the limit is used, not just respected
    }

    [Given(@"^""([^""]+)"" has a max concurrency of (\d+) per key ""([^""]+)""$")]
    public void GivenAMaxConcurrencyPerKey(string name, int limit, string key)
    {
        context.RegisterJob(name, job => job.LimitConcurrency(limit, perKey: p => p![key]!.ToString()));
        TakesOneMinute(name);
    }

    [When(@"^(\d+) jobs for customer (\d+) and (\d+) job for customer (\d+) are enqueued$")]
    public async Task WhenJobsForCustomersAreEnqueued(int first, int firstCustomer, int second, int secondCustomer)
    {
        const string name = "sync-customer";
        for (var i = 0; i < first; i++)
        {
            await context.EnqueueAsync(name, new JsonObject { ["customerId"] = firstCustomer });
        }

        for (var i = 0; i < second; i++)
        {
            await context.EnqueueAsync(name, new JsonObject { ["customerId"] = secondCustomer });
        }

        await RunToCompletionAsync(name, first + second);
    }

    [Then(@"^the jobs for customer (\d+) run one after the other$")]
    public void ThenTheJobsRunOneAfterTheOther(int customer)
    {
        var runs = RunsFor(customer).OrderBy(r => r.StartedAt).ToList();
        runs.Count.ShouldBe(2);
        runs[1].StartedAt.ShouldBeGreaterThanOrEqualTo(runs[0].EndedAt.ShouldNotBeNull(), "The second job started before the first ended.");
    }

    [Then(@"^the job for customer (\d+) runs in parallel with them$")]
    public void ThenTheJobRunsInParallel(int customer)
    {
        var run = RunsFor(customer).ShouldHaveSingleItem();
        context.Runs.Of("sync-customer").ShouldContain(other => other != run && other.StartedAt < run.EndedAt && run.StartedAt < other.EndedAt);
    }

    // ------------------------------------------------------------ overlapping cron runs

    [Given(@"^""([^""]+)"" has the overlap policy ""([^""]+)""$")]
    public void GivenTheOverlapPolicy(string name, string policy)
    {
        var overlap = Enum.Parse<OverlapPolicy>(policy);
        state.OverlapPolicy = overlap;
        context.RegisterJob(name, job => job.Overlap = overlap);
    }

    [Given(@"^the (\d\d:\d\d) run is still running at (\d\d:\d\d)$")]
    public async Task GivenTheRunIsStillRunning(string runAt, string stillAt)
    {
        var name = context.RegisteredJobNames.Single();
        context.Runs.SetBehaviour(name, run => context.Runs.Of(name)[0] == run ? run.BlockUntilCancelled() : Task.CompletedTask);
        var runTime = Today(runAt);
        context.SetCurrentTime(runTime.AddMinutes(-30));
        await context.AdvanceToAsync(runTime);
        context.Runs.Of(name).Single().IsRunning.ShouldBeTrue();
    }

    [When(@"^the (\d\d:\d\d) occurrence is due$")]
    public async Task WhenTheOccurrenceIsDue(string time)
    {
        await context.EnsureStartedAsync();
        var due = Today(time);
        if (due <= context.Clock.GetUtcNow())
        {
            due = due.AddDays(1);
        }

        state.OccurrenceDue = due;
        await context.AdvanceToAsync(due);
    }

    [Then(@"^the occurrence is recorded as ""([^""]+)""$")]
    public async Task ThenTheOccurrenceIsRecordedAs(string expected)
    {
        // The earlier run (still running) and the due occurrence, recorded without running.
        var executions = await context.Scheduler.GetExecutionsAsync(context.RegisteredJobNames.Single());
        executions.Count.ShouldBe(2);
        executions[0].State.ShouldBe(JobState.Running);
        (executions[1].State, executions[1].DueAt).ShouldBe((Enum.Parse<JobState>(expected), state.OccurrenceDue));
    }

    [Then(@"^no second run starts$")]
    public async Task ThenNoSecondRunStarts()
    {
        await context.WaitUntilIdleAsync();
        context.Runs.Of(context.RegisteredJobNames.Single()).ShouldHaveSingleItem();
    }

    [Then(@"^exactly one execution is created for that occurrence$")]
    public async Task ThenExactlyOneExecution()
    {
        var name = context.RegisteredJobNames.Single();
        (await context.Scheduler.GetExecutionsAsync(name)).ShouldHaveSingleItem();
        context.Runs.Of(name).ShouldHaveSingleItem();
    }

    // ------------------------------------------------------------ queues and time-to-live

    [Given(@"^the queues are declared in the order (.+)$")]
    public void GivenTheQueues(string list)
    {
        string[] queues = [.. list.Split('"').Where((_, i) => i % 2 == 1)];
        context.CronlynConfiguration.Add(c => c.Queues = queues);
    }

    [Given(@"^queues ""([^""]+)"" and ""([^""]+)"" both have pending jobs$")]
    public async Task GivenBothQueuesHavePendingJobs(string first, string second)
    {
        const string name = "queued-job";
        context.RegisterJob(name);
        context.CronlynConfiguration.Add(c => c.Node.Workers = 1);
        // Stored before the node starts, the lower-priority queue first, so only the priority can explain the order.
        foreach (var queue in new[] { second, first })
        {
            var now = context.Clock.GetUtcNow();
            var id = JobId.New(context.Clock);
            await context.SharedInMemoryStorage.EnqueueAsync(new NewJob { Id = id, JobName = name, State = JobState.Enqueued, Queue = queue, CreatedAt = now, DueAt = now });
            state.Jobs[queue] = id;
        }
    }

    /// <summary>No worker takes a job: the default queue is paused once the nodes start (jobs are still created), until "a worker is free".</summary>
    [Given(@"^no worker is free$")]
    public void GivenNoWorkerIsFree()
    {
        state.QueueHeld = true;
        context.AfterStart.Add(() => context.Scheduler.PauseQueueAsync("default"));
    }

    [When(@"^a worker is free$")]
    public async Task WhenAWorkerIsFree()
    {
        if (state.QueueHeld)
        {
            state.QueueHeld = false;
            await context.Scheduler.ResumeQueueAsync("default");
        }

        await context.WaitUntilIdleAsync();
    }

    [Then(@"^it takes the next job from ""([^""]+)"" first$")]
    public void ThenItTakesTheNextJobFrom(string queue)
    {
        var runs = context.Runs.Of("queued-job");
        runs.Count.ShouldBe(2);
        runs[0].JobId.ShouldBe(state.Jobs[queue]);
        runs[0].Context.Queue.ShouldBe(queue);
    }

    [Given(@"^""([^""]+)"" has a time-to-live of (\d+) minutes$")]
    public void GivenATimeToLive(string name, int minutes) => context.RegisterJob(name, job => job.TimeToLive = TimeSpan.FromMinutes(minutes));

    [Given(@"^every worker is busy$")]
    public async Task GivenEveryWorkerIsBusy()
    {
        context.CronlynConfiguration.Add(c => c.Node.Workers = 1);
        context.Runs.SetBehaviour(BusyJob, run => run.BlockUntilCancelled());
        await StartBlockedRunAsync(BusyJob);
    }

    // ------------------------------------------------------------ middleware

    [Given(@"^a middleware is registered for all jobs$")]
    public void GivenAMiddleware()
    {
        context.CronlynConfiguration.Add(c => c.UseMiddleware<RecordingMiddleware>());
        context.ServiceConfiguration.Add(s => s.AddSingleton<MiddlewareLog>());
        context.Runs.SetBehaviour(CronlynTestContext.DefaultJobName, run =>
        {
            run.Context.Services.GetRequiredService<MiddlewareLog>().Entries.Enqueue("job");
            return Task.CompletedTask;
        });
    }

    [Given(@"^a middleware that does not call next is registered for all jobs$")]
    public void GivenASkippingMiddleware() => context.CronlynConfiguration.Add(c => c.UseMiddleware<SkippingMiddleware>());

    [When(@"^a job runs$")]
    public async Task WhenAJobRuns()
    {
        await context.EnqueueAsync(CronlynTestContext.DefaultJobName);
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the middleware runs before and after the job, with the job context$")]
    public void ThenTheMiddlewareRunsAround()
    {
        var log = context.FirstNode.Host.Services.GetRequiredService<MiddlewareLog>();
        var id = context.LastJobId;
        string[] expected = [$"before test-job {id} attempt 1", "job", $"after test-job {id} attempt 1"];
        log.Entries.ShouldBe(expected);
    }

    [Then(@"^the job does not run$")]
    public async Task ThenTheJobDoesNotRun()
    {
        await context.WaitUntilIdleAsync();
        context.Runs.Of(CronlynTestContext.DefaultJobName).ShouldBeEmpty();
    }

    // ------------------------------------------------------------ helpers

    private async Task StartBlockedRunAsync(string name)
    {
        var id = await context.EnqueueAsync(name);
        await context.WaitUntilIdleAsync();
        state.Run = await context.Runs.WaitForRunAsync(r => r.JobId == id);
    }

    /// <summary>Each run takes one minute of fake time.</summary>
    private void TakesOneMinute(string name)
        => context.Runs.SetBehaviour(name, run => run.BlockOn(Task.Delay(TimeSpan.FromMinutes(1), context.Clock)));

    /// <summary>Moves the clock one minute at a time until every job of <paramref name="name"/> has succeeded.</summary>
    private async Task RunToCompletionAsync(string name, int count)
    {
        await context.WaitUntilIdleAsync();
        for (var i = 0; i < count * 2 && (await context.Scheduler.GetExecutionsAsync(name)).Count(j => j.State == JobState.Succeeded) < count; i++)
        {
            await context.AdvanceAsync(TimeSpan.FromMinutes(1));
        }

        (await context.Scheduler.GetExecutionsAsync(name)).Count(j => j.State == JobState.Succeeded).ShouldBe(count);
    }

    private IEnumerable<TestRun> RunsFor(int customer)
        => context.Runs.Of("sync-customer").Where(r => r.Payload!["customerId"]!.GetValue<int>() == customer);

    private DateTimeOffset Today(string time)
    {
        var day = DateOnly.FromDateTime(context.Clock.GetUtcNow().UtcDateTime);
        return new DateTimeOffset(day.ToDateTime(TimeOnly.Parse(time, CultureInfo.InvariantCulture)), TimeSpan.Zero);
    }

    private static Type ExceptionType(string name) => name switch
    {
        "HttpRequestException" => typeof(HttpRequestException),
        "ValidationException" => typeof(ValidationException),
        "TimeoutException" => typeof(TimeoutException),
        _ => typeof(InvalidOperationException),
    };

    private static Exception CreateException(string name) => (Exception)Activator.CreateInstance(ExceptionType(name), $"Simulated {name}.")!;

    [When(@"^I enqueue ""([^""]+)"" with Debounce and no idempotency key$")]
    public async Task WhenIEnqueueWithDebounceAndNoKey(string name)
            => context.LastException = await Should.ThrowAsync<CronlynException>(() => context.EnqueueAsync(name, options: new EnqueueOptions { Debounce = true }));
}
