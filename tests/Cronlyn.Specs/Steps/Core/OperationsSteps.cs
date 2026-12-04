using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: debounce, rate limits, queue pause, holiday calendars, backfill and "why didn't this job run?" (ExecutionAndReliability, Scheduling).</summary>
[Binding]
public sealed class OperationsSteps(CronlynTestContext context, CoreState state)
{
    // ------------------------------------------------------------ debounce

    [Given(@"^""([^""]+)"" was scheduled in (\d+) seconds with payload (\{.*\}) and debounce key ""([^""]+)""$")]
    public async Task GivenScheduledWithDebounce(string name, int seconds, string payload, string key)
        => state.FirstJobId = await ScheduleWithDebounceAsync(name, seconds, payload, key);

    [Given(@"^""([^""]+)"" is running with payload (\{.*\}) and debounce key ""([^""]+)""$")]
    public async Task GivenRunningWithDebounce(string name, string payload, string key)
    {
        var gate = new TaskCompletionSource();
        context.Runs.SetBehaviour(name, run => run.BlockOn(gate.Task));
        state.FirstJobId = await context.EnqueueAsync(name, JsonNode.Parse(payload)!.AsObject(), new EnqueueOptions { IdempotencyKey = key, Debounce = true });
        await context.Runs.WaitForRunAsync(r => r.JobId == state.FirstJobId);
    }

    [When(@"^""([^""]+)"" is scheduled in (\d+) seconds with payload (\{.*\}) and debounce key ""([^""]+)"", (\d+) seconds later$")]
    public async Task WhenScheduledAgainWithDebounce(string name, int seconds, string payload, string key, int later)
    {
        context.SetCurrentTime(context.Clock.GetUtcNow().AddSeconds(later));
        context.LastResult = await ScheduleWithDebounceAsync(name, seconds, payload, key);
    }

    [Then(@"^""([^""]+)"" has run (\d+) times?, with payload (\{.*\})$")]
    public void ThenHasRunWithPayload(string name, int times, string payload)
    {
        var runs = context.Runs.Of(name);
        runs.Count.ShouldBe(times);
        runs.ShouldAllBe(r => JsonNode.DeepEquals(r.Payload, JsonNode.Parse(payload)));
    }

    [Then(@"^the call returns a new job, due in (\d+) seconds with payload (\{.*\})$")]
    public async Task ThenTheCallReturnsANewJob(int seconds, string payload)
    {
        var id = context.ResultAs<JobId>();
        id.ShouldNotBe(state.FirstJobId);
        var job = await context.Scheduler.GetJobAsync(id);
        (job!.State, job.DueAt).ShouldBe((JobState.Scheduled, context.Clock.GetUtcNow().AddSeconds(seconds)));
        JsonNode.DeepEquals(JsonNode.Parse(job.Payload!), JsonNode.Parse(payload)).ShouldBeTrue();
    }

    // ------------------------------------------------------------ rate limits

    [Given(@"^""([^""]+)"" is limited to (\d+) executions? per minute$")]
    public void GivenARateLimit(string name, int executions)
        => context.RegisterJob(name, job => job.RateLimit(executions, TimeSpan.FromMinutes(1)));

    [Given(@"^""([^""]+)"" is limited to (\d+) executions? per minute per customer$")]
    public void GivenARateLimitPerCustomer(string name, int executions)
        => context.RegisterJob(name, job => job.RateLimitKey(p => p!["customerId"]!.ToString()).RateLimit(executions, TimeSpan.FromMinutes(1)));

    [When(@"^""([^""]+)"" is enqueued (\d+) times$")]
    public async Task WhenEnqueuedTimes(string name, int times)
    {
        for (var i = 0; i < times; i++)
        {
            await context.EnqueueAsync(name, new JsonObject { ["index"] = i });
        }

        await context.WaitUntilIdleAsync();
    }

    [When(@"^""([^""]+)"" is enqueued for customers (\d+), (\d+) and (\d+)$")]
    public async Task WhenEnqueuedForCustomers(string name, int first, int second, int third)
    {
        foreach (var customer in new[] { first, second, third })
        {
            await context.EnqueueAsync(name, new JsonObject { ["customerId"] = customer });
        }

        await context.WaitUntilIdleAsync();
    }

    [Then(@"^""([^""]+)"" has run (\d+) times, for customers (\d+) and (\d+)$")]
    public void ThenHasRunForCustomers(string name, int times, int first, int second)
    {
        var runs = context.Runs.Of(name);
        runs.Count.ShouldBe(times);
        runs.Select(r => (int)r.Payload!["customerId"]!).Order().ShouldBe(new[] { first, second }.Order());
    }

    [Then(@"^one ""([^""]+)"" job waits until (\S+), with a throttled attempt that does not count toward retries$")]
    public async Task ThenOneJobWaits(string name, string until)
    {
        // Jobs enqueued at the same instant are claimed in any order: whichever came last in its window waits.
        var waiting = (await context.Scheduler.GetExecutionsAsync(name)).Where(j => j.State != JobState.Succeeded).ToList();
        waiting.Count.ShouldBe(1);
        (waiting[0].State, waiting[0].DueAt).ShouldBe((JobState.Scheduled, CronlynTestContext.ParseTime(until)));
        var attempt = (await context.JobStorage.GetAttemptsAsync(waiting[0].Id)).ShouldHaveSingleItem();
        (attempt.Outcome, attempt.CountsTowardRetries, attempt.Metadata["cronlyn.throttled"]).ShouldBe((AttemptOutcome.Throttled, false, "rate-limit"));
    }

    // ------------------------------------------------------------ queue pause

    [Given(@"^""([^""]+)"" runs on the queue ""([^""]+)""$")]
    public void GivenRunsOnTheQueue(string name, string queue) => context.RegisterJob(name, job => job.Queue = queue);

    [When(@"^I pause the queue ""([^""]+)""$")]
    public async Task WhenIPauseTheQueue(string queue)
    {
        await context.EnsureStartedAsync();
        await context.Scheduler.PauseQueueAsync(queue);
        context.ExpectedAudit = ("pause-queue", queue);
    }

    [When(@"^I resume the queue ""([^""]+)""$")]
    public async Task WhenIResumeTheQueue(string queue)
    {
        await context.Scheduler.ResumeQueueAsync(queue);
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the queue ""([^""]+)"" is paused$")]
    public async Task ThenTheQueueIsPaused(string queue)
    {
        (await (await context.EnsureStartedAsync()).Scheduler.GetQueuesAsync()).ShouldContain(new QueueStatus(queue, IsPaused: true));
    }

    private async Task<JobId> ScheduleWithDebounceAsync(string name, int seconds, string payload, string key)
    {
        context.EnsureJobRegistered(name);
        await context.EnsureStartedAsync();
        var id = await context.Scheduler.ScheduleAsync(
            name, JsonSerializer.SerializeToElement(JsonNode.Parse(payload)), context.Clock.GetUtcNow().AddSeconds(seconds),
            new EnqueueOptions { IdempotencyKey = key, Debounce = true });
        context.LastJobId = id;
        await context.WaitUntilIdleAsync();
        return id;
    }
}
