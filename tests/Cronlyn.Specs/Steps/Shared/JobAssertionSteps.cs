using System.Globalization;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Steps.Shared;

/// <summary>Shared: assertions on runs, states, attempts and the audit log. See STEPS.md.</summary>
[Binding]
public sealed class JobAssertionSteps(CronlynTestContext context)
{
    [Then(@"^""([^""]+)"" has run (\d+) times?$")]
    public async Task ThenHasRun(string name, int times)
    {
        await context.WaitUntilIdleAsync();
        Assert.Equal(times, context.Runs.Of(name).Count);
    }

    [Then(@"^""([^""]+)"" has not run$")]
    public Task ThenHasNotRun(string name) => ThenHasRun(name, 0);

    [Then(@"^the job state is ""([^""]+)""$")]
    public async Task ThenTheJobStateIs(string state)
    {
        var expected = Enum.Parse<JobState>(state);
        if (context.JobStateOverride is { } read)
        {
            Assert.Equal(expected, await read());
            return;
        }

        await context.WaitUntilIdleAsync();
        var job = await context.Scheduler.GetJobAsync(context.LastJobId ?? throw new InvalidOperationException("No job in this scenario."));
        Assert.Equal(expected, job?.State);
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
        Assert.True(
            enqueuedNext || attempts.Any(a => a.Number == expected),
            $"Expected attempt {expected}; the job is {job.State} after {job.Attempt} attempts.");
    }

    [Then(@"^the (?:action|change) is recorded in the audit log$")]
    public async Task ThenRecordedInTheAuditLog()
    {
        var (action, target) = context.ExpectedAudit ?? throw new InvalidOperationException("No audited action in this scenario.");
        var page = await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = target });
        var entry = Assert.Single(page.Items, e => e.Action == action);
        Assert.Equal(("code", true), (entry.Source, entry.Succeeded));
        Assert.False(string.IsNullOrEmpty(entry.Actor));
    }
}
