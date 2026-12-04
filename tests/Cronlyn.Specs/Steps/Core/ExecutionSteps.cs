using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: ExecutionAndReliability.feature.</summary>
[Binding]
public sealed class ExecutionSteps(CronlynTestContext context, CoreState state)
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
        Assert.Equal(times, (await context.JobStorage.GetAttemptsAsync(job.Id)).Count);
        Assert.Equal(times, context.Runs.Of(name).Count);
    }

    [Then(@"^the delays between attempts are ([\d, and]+) seconds, each within (\d+)% either way$")]
    public async Task ThenTheDelaysAre(string list, int jitter)
    {
        var expected = list.Replace(" and ", ", ", StringComparison.Ordinal).Split(", ").Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToList();
        var attempts = await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value);
        var delays = attempts.Zip(attempts.Skip(1), (previous, next) => (next.StartedAt - previous.FinishedAt!.Value).TotalSeconds).ToList();
        Assert.Equal(expected.Count, delays.Count);
        foreach (var (delay, nominal) in delays.Zip(expected))
        {
            Assert.InRange(delay, nominal * (1 - jitter / 100.0), nominal * (1 + jitter / 100.0));
        }
    }

    [Then(@"^each attempt is recorded with its exception$")]
    public async Task ThenEachAttemptIsRecordedWithItsException()
    {
        var attempts = await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value);
        Assert.NotEmpty(attempts);
        Assert.All(attempts, a =>
        {
            Assert.Equal(AttemptOutcome.Failed, a.Outcome);
            Assert.Equal(state.ExpectedException!.FullName, a.ExceptionType);
            Assert.False(string.IsNullOrEmpty(a.ExceptionDetails));
        });
    }

    [When(@"^I retry ""([^""]+)"" through IJobScheduler$")]
    public async Task WhenIRetry(string name)
    {
        var id = context.LastJobId!.Value;
        Assert.Equal(name, (await context.Scheduler.GetJobAsync(id))!.JobName);
        await context.Scheduler.RetryAsync(id);
        context.ExpectedAudit = ("retry", id.ToString());
    }

    [Then(@"^""([^""]+)"" has a fresh budget of (\d+) attempts$")]
    public async Task ThenHasAFreshBudget(string name, int attempts)
    {
        var job = await context.Scheduler.GetJobAsync(context.LastJobId!.Value);
        Assert.Equal(context.DeadLetteredAttemptCount, job!.RetryBudgetStart);

        // It still fails: the replay gets exactly the policy's attempts again before it is dead-lettered once more.
        await context.RunPendingAsync();
        job = await context.Scheduler.GetJobAsync(context.LastJobId!.Value);
        Assert.Equal(JobState.DeadLettered, job!.State);
        Assert.Equal(context.DeadLetteredAttemptCount + attempts, job.Attempt);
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
        Assert.Single(await context.Scheduler.GetExecutionsAsync(job!.JobName));
    }

    [Then(@"^the call returns the id of the existing job$")]
    public void ThenTheCallReturnsTheExistingId() => Assert.Equal(state.FirstJobId, context.ResultAs<JobId>());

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
        Assert.True(state.Run!.IsRunning && !state.Run.CancellationToken.IsCancellationRequested, "The execution was stopped before its timeout.");

        context.Clock.Advance(TimeSpan.FromSeconds(1));
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^its CancellationToken is cancelled$")]
    public void ThenItsTokenIsCancelled() => Assert.True(state.Run!.CancellationToken.IsCancellationRequested);

    [Then(@"^the attempt is recorded as ""([^""]+)""$")]
    public async Task ThenTheAttemptIsRecordedAs(string outcome)
    {
        var attempts = await context.JobStorage.GetAttemptsAsync(state.Run!.JobId);
        Assert.Equal(Enum.Parse<AttemptOutcome>(outcome), attempts.Single(a => a.Number == state.Run.Attempt).Outcome);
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
        state.CancelWatch.Restart();
        await context.Scheduler.CancelAsync(context.LastJobId!.Value);
    }

    [Then(@"^the job's CancellationToken is signalled within 1 second$")]
    public async Task ThenTheTokenIsSignalledWithinOneSecond()
    {
        // Polled: the token's source is disposed once the job has ended, so its wait handle cannot be used.
        while (!state.Run!.CancellationToken.IsCancellationRequested && state.CancelWatch.Elapsed < TimeSpan.FromSeconds(1))
        {
            await Task.Delay(5);
        }

        Assert.True(state.Run.CancellationToken.IsCancellationRequested, "The token was not signalled within 1 second.");
    }

    // ------------------------------------------------------------ graceful shutdown

    [Given(@"^the host shutdown timeout is (\d+) seconds$")]
    public void GivenTheHostShutdownTimeout(int seconds)
        => context.ServiceConfiguration.Add(services => services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(seconds)));

    [Given(@"^(\d+) jobs are running, one needing (\d+) more seconds and one needing (\d+) more seconds$")]
    public async Task GivenJobsAreRunning(int count, int shortSeconds, int longSeconds)
    {
        Assert.Equal(2, count);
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
        await CronlynTestContext.EventuallyAsync(() => Task.FromResult(context.FirstNode.Engine.IsStopping), "the node is stopping");
    }

    [Then(@"^no new job is picked up$")]
    public async Task ThenNoNewJobIsPickedUp()
    {
        var id = await context.Scheduler.EnqueueAsync("long-task", System.Text.Json.JsonSerializer.SerializeToElement(new JsonObject { ["seconds"] = 1 }));
        await context.WaitUntilIdleAsync();
        Assert.Equal(JobState.Enqueued, (await context.Scheduler.GetJobAsync(id))!.State);
        Assert.DoesNotContain(context.Runs.All, r => r.JobId == id);
    }

    [Then(@"^the job needing (\d+) more seconds ends in state ""([^""]+)""$")]
    public async Task ThenTheShortJobEndsIn(int seconds, string expected)
    {
        context.Clock.Advance(TimeSpan.FromSeconds(seconds));
        var final = Enum.Parse<JobState>(expected);
        await CronlynTestContext.EventuallyAsync(
            async () => (await context.Scheduler.GetJobAsync(state.ShortJobId))!.State == final, $"the short job is {final}");
    }

    [Then(@"^the job needing (\d+) more seconds has its CancellationToken signalled after (\d+) seconds$")]
    public async Task ThenTheLongJobIsSignalledAfter(int seconds, int after)
    {
        context.Clock.SetUtcNow(state.ShutdownStartedAt.AddSeconds(after - 1));
        await Task.Yield();
        Assert.False(state.LongRun!.CancellationToken.IsCancellationRequested, $"Signalled before {after} seconds.");
        context.Clock.SetUtcNow(state.ShutdownStartedAt.AddSeconds(after));
        await CronlynTestContext.EventuallyAsync(() => Task.FromResult(state.LongRun.CancellationToken.IsCancellationRequested), "the long job's token is signalled");
    }

    [Then(@"^that job is released for another node without counting as a failed attempt$")]
    public async Task ThenThatJobIsReleased()
    {
        await state.StopTask!;
        var job = await context.Scheduler.GetJobAsync(state.LongJobId);
        Assert.Equal(JobState.Enqueued, job!.State);
        job.NodeId.ShouldBe(context.FirstNode.Name); // the node of its last attempt, until another node claims it
        var attempt = (await context.JobStorage.GetAttemptsAsync(state.LongJobId)).Single();
        Assert.Equal(AttemptOutcome.Released, attempt.Outcome);
        Assert.False(attempt.CountsTowardRetries);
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
        Assert.Equal(10, runs.Count);
        var maxParallel = runs.Max(r => runs.Count(o => o.StartedAt <= r.StartedAt && r.StartedAt < o.EndedAt));
        Assert.InRange(maxParallel, 1, limit);
        Assert.Equal(limit, maxParallel); // the limit is used, not just respected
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
        Assert.Equal(2, runs.Count);
        Assert.True(runs[1].StartedAt >= runs[0].EndedAt, "The second job started before the first ended.");
    }

    [Then(@"^the job for customer (\d+) runs in parallel with them$")]
    public void ThenTheJobRunsInParallel(int customer)
    {
        var run = Assert.Single(RunsFor(customer));
        Assert.Contains(context.Runs.Of("sync-customer"), other => other != run && other.StartedAt < run.EndedAt && run.StartedAt < other.EndedAt);
    }

    // ------------------------------------------------------------ overlapping cron runs

    [Given(@"^""([^""]+)"" has the overlap policy ""([^""]+)""$")]
    public void GivenTheOverlapPolicy(string name, string policy)
    {
        var overlap = Enum.Parse<OverlapPolicy>(policy);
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
        Assert.True(context.Runs.Of(name).Single().IsRunning);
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
        Assert.Equal(2, executions.Count);
        Assert.Equal(JobState.Running, executions[0].State);
        Assert.Equal((Enum.Parse<JobState>(expected), state.OccurrenceDue), (executions[1].State, executions[1].DueAt));
    }

    [Then(@"^no second run starts$")]
    public async Task ThenNoSecondRunStarts()
    {
        await context.WaitUntilIdleAsync();
        Assert.Single(context.Runs.Of(context.RegisteredJobNames.Single()));
    }

    [Then(@"^exactly one execution is created for that occurrence$")]
    public async Task ThenExactlyOneExecution()
    {
        var name = context.RegisteredJobNames.Single();
        Assert.Single(await context.Scheduler.GetExecutionsAsync(name));
        Assert.Single(context.Runs.Of(name));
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

    [When(@"^a worker is free$")]
    public Task WhenAWorkerIsFree() => context.WaitUntilIdleAsync();

    [Then(@"^it takes the next job from ""([^""]+)"" first$")]
    public void ThenItTakesTheNextJobFrom(string queue)
    {
        var runs = context.Runs.Of("queued-job");
        Assert.Equal(2, runs.Count);
        Assert.Equal(state.Jobs[queue], runs[0].JobId);
        Assert.Equal(queue, runs[0].Context.Queue);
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
        Assert.Equal([$"before test-job {id} attempt 1", "job", $"after test-job {id} attempt 1"], [.. log.Entries]);
    }

    [Then(@"^the job does not run$")]
    public async Task ThenTheJobDoesNotRun()
    {
        await context.WaitUntilIdleAsync();
        Assert.Empty(context.Runs.Of(CronlynTestContext.DefaultJobName));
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

        Assert.Equal(count, (await context.Scheduler.GetExecutionsAsync(name)).Count(j => j.State == JobState.Succeeded));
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
}
