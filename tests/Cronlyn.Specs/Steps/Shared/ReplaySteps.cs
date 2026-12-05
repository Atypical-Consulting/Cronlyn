using System.Text.RegularExpressions;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Steps.Shared;

/// <summary>
/// Shared: jobs that ended without running (cancelled, expired), waiting and succeeded jobs, and what <c>CancelAsync</c> and <c>RetryAsync</c>
/// return. These jobs are written to the storage directly, in a queue no node takes jobs from, so they need no registration and can be
/// given after the nodes started (a running job, for example).
/// </summary>
[Binding]
public sealed partial class ReplaySteps(CronlynTestContext context)
{
    /// <summary>A queue no node takes jobs from: a replayed job waits there, enqueued.</summary>
    private const string Held = "held";

    private readonly Dictionary<string, CancelResult> _cancelled = [];
    private DateTimeOffset? _finishedAt;

    private IJobStorage Storage => context.IsStarted ? context.JobStorage : context.SharedInMemoryStorage;

    [Given(@"^""([^""]+)"" was cancelled before it started$")]
    public async Task GivenWasCancelledBeforeItStarted(string name)
    {
        var id = await StoreHeldAsync(name);
        (await Storage.RequestCancellationAsync(id, context.Clock.GetUtcNow())).ShouldBe(CancelResult.Cancelled);
    }

    [Given(@"^""([^""]+)"" expired before it started$")]
    public async Task GivenExpiredBeforeItStarted(string name)
    {
        var id = await StoreHeldAsync(name, expires: true);
        (await Storage.ExpireJobsAsync(context.Clock.GetUtcNow())).ShouldBe([id]);
    }

    [Given(@"^""([^""]+)"" is enqueued$")]
    public Task GivenIsEnqueued(string name) => StoreHeldAsync(name);

    [Given(@"^""([^""]+)"" succeeded after 1 attempt$")]
    public async Task GivenSucceededAfterOneAttempt(string name)
    {
        var id = await StoreHeldAsync(name);
        var now = context.Clock.GetUtcNow();
        var lease = await Storage.TryAcquireAsync(new AcquireRequest { NodeId = "spec-node", Queues = [Held], JobNames = [name], Now = now });
        lease.ShouldNotBeNull().Job.Id.ShouldBe(id);
        (await Storage.CompleteAttemptAsync(lease, new AttemptCompletion { Outcome = AttemptOutcome.Succeeded, NewState = JobState.Succeeded, FinishedAt = now })).ShouldBeTrue();
        _finishedAt = now;
    }

    [When(@"^I cancel each of them through IJobScheduler$")]
    public async Task WhenICancelEachOfThem()
    {
        var scheduler = (await context.EnsureStartedAsync()).Scheduler;
        foreach (var job in (await context.JobStorage.QueryJobsAsync(new JobQuery { Limit = 100 })).Items)
        {
            _cancelled[job.JobName] = await scheduler.CancelAsync(job.Id);
        }
    }

    [Then(@"^the results are (.+)$")]
    public void ThenTheResultsAre(string results)
    {
        var expected = ResultForJob().Matches(results).ToDictionary(m => m.Groups[2].Value, m => Enum.Parse<CancelResult>(m.Groups[1].Value), StringComparer.Ordinal);
        expected.Count.ShouldBe(3);
        _cancelled.ShouldBe(expected, ignoreOrder: true);
    }

    [Then(@"^the call returns (true|false)$")]
    public void ThenTheCallReturns(bool expected) => context.LastResult.ShouldBe(expected);

    [Then(@"^""([^""]+)"" is enqueued again$")]
    public async Task ThenIsEnqueuedAgain(string name)
    {
        var job = await context.FindLatestJobAsync(name);
        (job?.State, job?.ExpiresAt, job?.FinishedAt).ShouldBe((JobState.Enqueued, (DateTimeOffset?)null, (DateTimeOffset?)null));
    }

    [Then(@"^""([^""]+)"" is still succeeded with its result$")]
    public async Task ThenIsStillSucceeded(string name)
    {
        var job = await context.FindLatestJobAsync(name);
        (job?.State, job?.Attempt, job?.FinishedAt).ShouldBe((JobState.Succeeded, 1, _finishedAt));
    }

    [Then(@"^""([^""]+)"" is still running$")]
    public async Task ThenIsStillRunning(string name) => ((await context.FindLatestJobAsync(name))?.State).ShouldBe(JobState.Running);

    /// <summary>Stores a waiting <paramref name="name"/> job in <see cref="Held"/> and makes it the scenario's job.</summary>
    private async Task<JobId> StoreHeldAsync(string name, bool expires = false)
    {
        var now = context.Clock.GetUtcNow();
        var id = new JobId(Guid.CreateVersion7(now));
        await Storage.EnqueueAsync(new NewJob
        {
            Id = id,
            JobName = name,
            State = JobState.Enqueued,
            Queue = Held,
            CreatedAt = now,
            DueAt = now,
            ExpiresAt = expires ? now : null,
        });
        context.LastJobId = id;
        return id;
    }

    [GeneratedRegex(@"""(\w+)"" for ""([^""]+)""")]
    private static partial Regex ResultForJob();
}
