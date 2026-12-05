using Cronlyn.Storage;

namespace Cronlyn.Specs.Steps.Shared;

/// <summary>Scenario state of a bulk replay: the dead-lettered jobs a Given created, and the filter the When step replayed with.</summary>
public sealed class BulkRetryState
{
    public List<(JobId Id, string Name, DateTimeOffset At)> Jobs { get; } = [];

    /// <summary>Name and creation range [From, To) the When step replayed; null: every job.</summary>
    public (string Name, DateTimeOffset From, DateTimeOffset To)? Filter { get; set; }

    public IReadOnlyList<JobId> Matching => [.. Jobs.Where(Matches).Select(j => j.Id)];

    public IReadOnlyList<JobId> Others => [.. Jobs.Where(j => !Matches(j)).Select(j => j.Id)];

    private bool Matches((JobId Id, string Name, DateTimeOffset At) job)
        => (Filter is not { } f || (job.Name == f.Name && job.At >= f.From && job.At < f.To))
            && (TagFilter is null || TagFilter.All(t => TagsOf.GetValueOrDefault(job.Id)?.GetValueOrDefault(t.Key) == t.Value));

    /// <summary><c>HH:mm</c> on the scenario's current day (UTC).</summary>
    public static DateTimeOffset Today(CronlynTestContext context, string time)
        => new DateTimeOffset(context.Clock.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero) + TimeSpan.Parse(time, System.Globalization.CultureInfo.InvariantCulture);

    public Dictionary<JobId, IReadOnlyDictionary<string, string>> TagsOf { get; } = [];

    public IReadOnlyDictionary<string, string>? TagFilter { get; set; }
}

/// <summary>Shared by ExecutionAndReliability, Dashboard and MCPServer: dead-lettered jobs to replay in bulk, and what a bulk replay did.</summary>
[Binding]
public sealed class BulkRetrySteps(CronlynTestContext context, BulkRetryState state)
{
    /// <summary>
    /// Each row: a job (registered with one attempt and made to throw) enqueued and dead-lettered at its time (<c>dead-lettered at</c>, or now),
    /// in time order, with its tags if the table has a <c>tags</c> column (written <c>k=v, k2=v2</c>).
    /// </summary>
    [Given(@"^these dead-lettered jobs:$")]
    public async Task GivenTheseDeadLetteredJobs(DataTable table)
    {
        var timed = table.ContainsColumn("dead-lettered at");
        var rows = table.Rows
            .Select(r => (
                Name: r["job"],
                At: timed ? CronlynTestContext.ParseTime(r["dead-lettered at"]) : context.Clock.GetUtcNow(),
                Tags: table.ContainsColumn("tags") ? Core.TagsSteps.ParseTagList(r["tags"]) : null))
            .OrderBy(r => r.At)
            .ToList();
        foreach (var name in rows.Select(r => r.Name).Distinct())
        {
            Register(name);
        }

        foreach (var (name, at, tags) in rows)
        {
            if (timed)
            {
                context.SetCurrentTime(at);
            }

            var id = await context.EnqueueAsync(name, options: tags is null ? null : new EnqueueOptions { Tags = tags });
            state.Jobs.Add((id, name, at));
            if (tags is not null)
            {
                state.TagsOf[id] = tags;
            }

            await context.WaitUntilIdleAsync();
        }

        await AssertDeadLetteredAsync(state.Jobs.Select(j => j.Id));
    }

    [Given(@"^(\d+) ""([^""]+)"" jobs are dead-lettered$")]
    public async Task GivenJobsAreDeadLettered(int count, string name)
    {
        Register(name);
        var at = context.Clock.GetUtcNow();
        for (var i = 0; i < count; i++)
        {
            state.Jobs.Add((await context.EnqueueAsync(name), name, at));
        }

        await context.WaitUntilIdleAsync();
        await AssertDeadLetteredAsync(state.Jobs.Select(j => j.Id));
    }

    [Then(@"^(\d+) jobs are replayed with a fresh retry budget$")]
    public async Task ThenJobsAreReplayed(int count)
    {
        state.Matching.Count.ShouldBe(count);
        await context.WaitUntilIdleAsync();
        foreach (var id in state.Matching)
        {
            await AssertReplayedAsync(context, id);
        }
    }

    [Then(@"^the other dead-lettered jobs are left as they are$")]
    public async Task ThenTheOthersAreLeft()
    {
        state.Others.ShouldNotBeEmpty();
        foreach (var id in state.Others)
        {
            var job = (await context.JobStorage.GetJobAsync(id)).ShouldNotBeNull();
            (job.State, job.Attempt, job.RetryBudgetStart).ShouldBe((JobState.DeadLettered, 1, 0), $"Job {id} ({job.JobName}) was touched.");
        }
    }

    [Then(@"^each replay is recorded in the audit log((?: with the operator's identity| with the agent's identity)?)$")]
    public async Task ThenEachReplayIsAudited(string identity)
    {
        var (actor, source) = identity switch
        {
            "" => ("code", "code"),
            var s when s.Contains("operator", StringComparison.Ordinal) => (Dashboard.DashboardDriver.Operator, "dashboard"),
            _ => (CronlynTestContext.McpAgentName, "mcp"),
        };

        foreach (var id in state.Matching)
        {
            var entries = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = id.ToString() })).Items;
            var entry = entries.ShouldHaveSingleItem();
            (entry.Action, entry.Actor, entry.Source, entry.Succeeded).ShouldBe(("retry", actor, source, true));
        }

        foreach (var id in state.Others)
        {
            (await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = id.ToString() })).Items.ShouldBeEmpty();
        }
    }

    /// <summary>A fresh budget from attempt 1, and a second attempt that ran or is about to (it fails again: the job still throws).</summary>
    public static async Task AssertReplayedAsync(CronlynTestContext context, JobId id)
    {
        var job = (await context.JobStorage.GetJobAsync(id)).ShouldNotBeNull();
        job.RetryBudgetStart.ShouldBe(1, $"Job {id} was not replayed.");
        var attempts = await context.JobStorage.GetAttemptsAsync(id);
        (attempts.Any(a => a.Number == 2) || job.State is JobState.Enqueued or JobState.Scheduled).ShouldBeTrue($"Job {id} has no second attempt.");
    }

    private void Register(string name)
    {
        if (!context.IsStarted)
        {
            context.RegisterJob(name, job => job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1)));
        }

        context.Runs.Throw(name, () => new InvalidOperationException($"Simulated failure of '{name}'."));
    }

    private async Task AssertDeadLetteredAsync(IEnumerable<JobId> ids)
    {
        foreach (var id in ids)
        {
            (await context.JobStorage.GetJobAsync(id)).ShouldNotBeNull().State.ShouldBe(JobState.DeadLettered);
        }
    }
}
