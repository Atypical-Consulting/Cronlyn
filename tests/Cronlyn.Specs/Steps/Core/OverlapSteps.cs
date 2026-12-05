using System.Globalization;
using Cronlyn.Engine;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: the 0.2 scenarios of Scheduling.feature: misfire threshold, overlap policies, manual triggers, payload-less delayed jobs.</summary>
[Binding]
public sealed class OverlapSteps(CronlynTestContext context, CoreState state)
{
    [Given(@"^the misfire threshold is (\d+) minutes$")]
    public void GivenTheMisfireThreshold(int minutes) => context.CronlynConfiguration.Add(c => c.MisfireThreshold = TimeSpan.FromMinutes(minutes));

    [Then(@"^the (\d\d:\d\d) occurrence starts at (\d\d:\d\d) while the (\d\d:\d\d) run is still running$")]
    public async Task ThenTheOccurrenceStartsWhileStillRunning(string occurrence, string startsAt, string previous)
    {
        await context.WaitUntilIdleAsync();
        (await StartOfAsync(occurrence)).ShouldBe(Today(startsAt));
        (await RunOfAsync(previous)).IsRunning.ShouldBeTrue();
    }

    /// <summary>The run of that occurrence blocks on the fake clock until the given time; the others end at once.</summary>
    [Given(@"^the (\d\d:\d\d) run needs until (\d\d:\d\d)$")]
    public async Task GivenTheRunNeedsUntil(string runAt, string until)
    {
        var name = context.RegisteredJobNames.Single();
        context.Runs.SetBehaviour(name, run =>
        {
            if (context.Runs.Of(name)[0] != run)
            {
                return Task.CompletedTask;
            }

            var end = Today(until);
            context.WakeUps.Add(end);
            return run.BlockOn(Task.Delay(end - run.StartedAt, context.Clock));
        });
        await StartFirstRunAsync(runAt);
    }

    [Given(@"^the (\d\d:\d\d) run is still running at (\d\d:\d\d) and stops when it is cancelled$")]
    public async Task GivenTheRunStopsWhenCancelled(string runAt, string stillAt)
    {
        var name = context.RegisteredJobNames.Single();
        context.Runs.SetBehaviour(name, run => context.Runs.Of(name)[0] == run ? run.BlockUntilCancelled() : Task.CompletedTask);
        await StartFirstRunAsync(runAt);
        Today(stillAt).ShouldBeGreaterThan(context.Clock.GetUtcNow());
    }

    /// <summary>With two nodes on one storage, the run is held by one node and the occurrence is inserted while it is Running.</summary>
    [Given(@"^the (\d\d:\d\d) run is still running at (\d\d:\d\d) on the other node$")]
    public async Task GivenTheRunIsRunningOnTheOtherNode(string runAt, string stillAt)
    {
        context.NodeCount.ShouldBe(2);
        var name = context.RegisteredJobNames.Single();
        context.Runs.SetBehaviour(name, run => context.Runs.Of(name)[0] == run ? run.BlockUntilCancelled() : Task.CompletedTask);
        await StartFirstRunAsync(runAt);
        Today(stillAt).ShouldBeGreaterThan(context.Clock.GetUtcNow());
        var running = (await context.Scheduler.GetExecutionsAsync(name)).ShouldHaveSingleItem();
        running.State.ShouldBe(JobState.Running);
        running.NodeId.ShouldNotBeNull();
    }

    [Then(@"^the (\d\d:\d\d) occurrence started at (\d\d:\d\d)$")]
    public async Task ThenTheOccurrenceStartedAt(string occurrence, string at)
    {
        await context.WaitUntilIdleAsync();
        (await StartOfAsync(occurrence)).ShouldBe(Today(at));
    }

    [Then(@"^the (\d\d:\d\d) occurrence is recorded as ""([^""]+)""$")]
    [Then(@"^the (\d\d:\d\d) execution is ""([^""]+)""$")]
    public async Task ThenTheOccurrenceStateIs(string occurrence, string expected)
    {
        await context.WaitUntilIdleAsync();
        (await OccurrenceAsync(occurrence)).State.ShouldBe(Enum.Parse<JobState>(expected));
    }

    [Then(@"^the (\d\d:\d\d) occurrence starts at (\d\d:\d\d), once the (\d\d:\d\d) run has stopped$")]
    public async Task ThenTheOccurrenceStartsOnceStopped(string occurrence, string at, string previous)
    {
        await context.WaitUntilIdleAsync();
        (await StartOfAsync(occurrence)).ShouldBe(Today(at));
        var stopped = await RunOfAsync(previous);
        var started = await RunOfAsync(occurrence);
        stopped.IsRunning.ShouldBeFalse();
        stopped.EndedAt!.Value.ShouldBeLessThanOrEqualTo(started.StartedAt);
    }

    [Then(@"^the (\d\d:\d\d), (\d\d:\d\d) and (\d\d:\d\d) occurrences of ""([^""]+)"" started at (\d\d:\d\d), (\d\d:\d\d) and (\d\d:\d\d)$")]
    public async Task ThenTheOccurrencesStartedAt(string first, string second, string third, string name, string firstAt, string secondAt, string thirdAt)
    {
        name.ShouldBe(context.RegisteredJobNames.Single());
        await context.WaitUntilIdleAsync();
        (await StartOfAsync(first)).ShouldBe(Today(firstAt));
        (await StartOfAsync(second)).ShouldBe(Today(secondAt));
        (await StartOfAsync(third)).ShouldBe(Today(thirdAt));
    }

    [Then(@"^at most 1 run of ""([^""]+)"" was running at any time$")]
    public void ThenAtMostOneRunAtATime(string name)
    {
        var runs = context.Runs.Of(name);
        var now = context.Clock.GetUtcNow();
        foreach (var run in runs)
        {
            runs.ShouldNotContain(other => other != run && other.StartedAt < (run.EndedAt ?? now) && run.StartedAt < (other.EndedAt ?? now));
        }
    }

    /// <summary>
    /// Stored before the nodes start, as a dead node's requeued run leaves them: the earlier occurrence back in the queue next to the
    /// waiting one, both with the job's overlap policy. Every run blocks, so a run that started stays Running.
    /// </summary>
    [Given(@"^the (\d\d:\d\d) run was requeued after its node died, while the (\d\d:\d\d) occurrence is waiting$")]
    public async Task GivenTheRunWasRequeued(string requeued, string waiting)
    {
        var name = context.RegisteredJobNames.Single();
        var policy = state.OverlapPolicy.ShouldNotBeNull("Set the overlap policy first.");
        context.Runs.SetBehaviour(name, run => run.BlockUntilCancelled());
        context.SetCurrentTime(Today(waiting).AddSeconds(30));
        foreach (var occurrence in new[] { Today(requeued), Today(waiting) })
        {
            await context.SharedInMemoryStorage.EnqueueAsync(new NewJob
            {
                Id = JobId.New(context.Clock),
                JobName = name,
                State = JobState.Enqueued,
                CreatedAt = occurrence,
                DueAt = occurrence,
                OccurrenceKey = ScheduleMath.OccurrenceKey(name, occurrence),
                RecurringJobName = name,
                Overlap = policy,
            });
        }
    }

    [When(@"^both nodes claim jobs at the same time$")]
    public async Task WhenBothNodesClaim()
    {
        context.NodeCount.ShouldBe(2);
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^exactly 1 execution of ""([^""]+)"" is ""([^""]+)""$")]
    public async Task ThenExactlyOneExecutionIs(string name, string expected)
        => (await context.Scheduler.GetExecutionsAsync(name)).Count(j => j.State == Enum.Parse<JobState>(expected)).ShouldBe(1);

    [When(@"^I trigger ""([^""]+)"" at (\d\d:\d\d)$")]
    public async Task WhenITriggerAt(string name, string at)
    {
        await context.AdvanceToAsync(Today(at));
        context.LastJobId = await context.Scheduler.TriggerRecurringAsync(name);
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the triggered execution starts at (\d\d:\d\d) while the (\d\d:\d\d) run is still running$")]
    public async Task ThenTheTriggeredExecutionStarts(string at, string previous)
    {
        var id = context.LastJobId.ShouldNotBeNull();
        (await context.Runs.WaitForRunAsync(r => r.JobId == id)).StartedAt.ShouldBe(Today(at));
        (await RunOfAsync(previous)).IsRunning.ShouldBeTrue();
    }

    [Given(@"^""([^""]+)"" takes no payload$")]
    public void GivenTakesNoPayload(string name) => context.CronlynConfiguration.Add(c => c.AddJob<NoPayloadTestJob>(name));

    [When(@"^I schedule ""([^""]+)"" without a payload to run in (\d+) (second|minute|hour|day)s?$")]
    public async Task WhenIScheduleWithoutAPayload(string name, int amount, string unit)
    {
        await context.EnsureStartedAsync();
        context.LastJobId = await context.Scheduler.ScheduleAsync<NoPayloadTestJob>(CronlynTestContext.ParseDuration(amount, unit));
        (await context.Scheduler.GetJobAsync(context.LastJobId.Value)).ShouldNotBeNull().JobName.ShouldBe(name);
        await context.WaitUntilIdleAsync();
    }

    private async Task StartFirstRunAsync(string runAt)
    {
        var runTime = Today(runAt);
        context.SetCurrentTime(runTime.AddMinutes(-30));
        await context.AdvanceToAsync(runTime);
        context.Runs.Of(context.RegisteredJobNames.Single()).Single().IsRunning.ShouldBeTrue();
    }

    private async Task<TestRun> RunOfAsync(string occurrence)
    {
        var id = (await OccurrenceAsync(occurrence)).Id;
        return context.Runs.Of(context.RegisteredJobNames.Single()).Single(r => r.JobId == id);
    }

    private async Task<JobExecution> OccurrenceAsync(string occurrence)
    {
        var name = context.RegisteredJobNames.Single();
        var key = ScheduleMath.OccurrenceKey(name, Today(occurrence));
        return (await context.Scheduler.GetExecutionsAsync(name)).Where(j => j.OccurrenceKey == key).ShouldHaveSingleItem();
    }

    /// <summary>When the run of that occurrence started (its first attempt), or null if it has not.</summary>
    private async Task<DateTimeOffset?> StartOfAsync(string occurrence)
    {
        var attempts = await context.JobStorage.GetAttemptsAsync((await OccurrenceAsync(occurrence)).Id);
        return attempts.Count == 0 ? null : attempts[0].StartedAt;
    }

    private DateTimeOffset Today(string time)
    {
        var day = DateOnly.FromDateTime(context.Clock.GetUtcNow().UtcDateTime);
        return new DateTimeOffset(day.ToDateTime(TimeOnly.Parse(time, CultureInfo.InvariantCulture)), TimeSpan.Zero);
    }
}
