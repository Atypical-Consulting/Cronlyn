using System.Globalization;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Steps.Shared;

/// <summary>Shared: assertions on runs, states, attempts and the audit log. See STEPS.md.</summary>
[Binding]
public sealed class JobAssertionSteps(CronlynTestContext context)
{
    [Given(@"^""([^""]+)"" has run (\d+) times?$")]
    [Then(@"^""([^""]+)"" has run (\d+) times?$")]
    public async Task ThenHasRun(string name, int times)
    {
        await context.WaitUntilIdleAsync();
        context.Runs.Of(name).Count.ShouldBe(times);
    }

    [Then(@"^""([^""]+)"" has not run$")]
    public Task ThenHasNotRun(string name) => ThenHasRun(name, 0);

    [Then(@"^the job state is ""([^""]+)""$")]
    public async Task ThenTheJobStateIs(string state)
    {
        var expected = Enum.Parse<JobState>(state);
        if (context.JobStateOverride is { } read)
        {
            (await read()).ShouldBe(expected);
            return;
        }

        await context.WaitUntilIdleAsync();
        var job = await context.Scheduler.GetJobAsync(context.LastJobId ?? throw new InvalidOperationException("No job in this scenario."));
        (job?.State).ShouldBe(expected);
    }

    /// <summary>After a replay: the job has an attempt (started, or enqueued) beyond those it had when it was dead-lettered.</summary>
    [Then(@"^a new attempt is enqueued((?: with attempt number \d+)?)$")]
    public async Task ThenANewAttemptIsEnqueued(string numberPart)
    {
        var id = context.LastJobId ?? throw new InvalidOperationException("No job in this scenario.");
        var job = await context.Scheduler.GetJobAsync(id) ?? throw new InvalidOperationException($"Job {id} not found.");
        var attempts = await context.JobStorage.GetAttemptsAsync(id);
        var expected = numberPart.Length == 0 ? context.DeadLetteredAttemptCount + 1 : int.Parse(numberPart.Split(' ')[^1], CultureInfo.InvariantCulture);

        var enqueuedNext = job.State is JobState.Enqueued or JobState.Scheduled && job.Attempt + 1 == expected;
        (enqueuedNext || attempts.Any(a => a.Number == expected)).ShouldBeTrue($"Expected attempt {expected}; the job is {job.State} after {job.Attempt} attempts.");
    }

    [Then(@"^the (?:action|change) is recorded in the audit log$")]
    public async Task ThenRecordedInTheAuditLog()
    {
        var (action, target) = context.ExpectedAudit ?? throw new InvalidOperationException("No audited action in this scenario.");
        var page = await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = target });
        var entry = page.Items.Where(e => e.Action == action).ShouldHaveSingleItem();
        (entry.Source, entry.Succeeded).ShouldBe(("code", true));
        entry.Actor.ShouldNotBeNullOrEmpty();
    }
}
