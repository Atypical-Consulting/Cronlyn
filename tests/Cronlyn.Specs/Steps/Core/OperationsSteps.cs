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
