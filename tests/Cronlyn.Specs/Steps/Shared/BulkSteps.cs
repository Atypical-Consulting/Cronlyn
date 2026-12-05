using System.Globalization;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Steps.Shared;

/// <summary>Shared: <c>QueryJobsAsync</c> and the bulk calls <c>CancelManyAsync</c> and <c>DeleteManyAsync</c> (ExecutionAndReliability.feature).</summary>
[Binding]
public sealed class BulkSteps(CronlynTestContext context)
{
    private readonly List<(JobId Id, string Name, DateTimeOffset CreatedAt)> _jobs = [];
    private readonly List<Page<JobExecution>> _pages = [];

    [Given(@"^(\d+) ""([^""]+)"" jobs? (?:is|are) enqueued$")]
    public async Task GivenJobsAreEnqueued(int count, string name)
    {
        for (var i = 0; i < count; i++)
        {
            _jobs.Add((await ReplaySteps.StoreHeldAsync(context, name), name, context.Clock.GetUtcNow()));
        }
    }

    /// <summary>Columns <c>job | created at | state</c>: held jobs stored as they are; columns <c>job | tags</c>: see <see cref="Core.TagsSteps.StoreTaggedJobsAsync"/>.</summary>
    [Given(@"^these jobs:$")]
    public async Task GivenTheseJobs(DataTable table)
    {
        if (!table.ContainsColumn("created at"))
        {
            await Core.TagsSteps.StoreTaggedJobsAsync(context, table);
            return;
        }

        foreach (var row in table.Rows)
        {
            var (name, created) = (row["job"], CronlynTestContext.ParseTime(row["created at"]));
            _jobs.Add((await ReplaySteps.StoreHeldAsync(context, name, created, Enum.Parse<JobState>(row["state"])), name, created));
        }
    }

    [Given(@"^(\d+) ""([^""]+)"" jobs were created one second apart$")]
    [Given(@"^there are (\d+) ""([^""]+)"" executions$")]
    public async Task GivenJobsCreatedOneSecondApart(int count, string name)
    {
        var first = context.Clock.GetUtcNow().AddSeconds(-count);
        for (var i = 0; i < count; i++)
        {
            var created = first.AddSeconds(i);
            _jobs.Add((await ReplaySteps.StoreHeldAsync(context, name, created), name, created));
        }
    }

    [When(@"^I cancel the ""([^""]+)"" jobs through IJobScheduler$")]
    public async Task WhenICancelTheJobs(string name)
        => context.LastResult = await (await context.EnsureStartedAsync()).Scheduler.CancelManyAsync(new JobFilter { JobName = name });

    [When(@"^I delete the ""([^""]+)"" jobs created before (\S+) through IJobScheduler$")]
    public async Task WhenIDeleteTheJobsCreatedBefore(string name, string before)
        => context.LastResult = await (await context.EnsureStartedAsync()).Scheduler.DeleteManyAsync(
            new JobFilter { JobName = name, CreatedBefore = CronlynTestContext.ParseTime(before) });

    [When(@"^I delete the jobs that match an empty filter through IJobScheduler$")]
    public async Task WhenIDeleteWithAnEmptyFilter()
    {
        var scheduler = (await context.EnsureStartedAsync()).Scheduler;
        context.LastException = await Should.ThrowAsync<CronlynException>(() => scheduler.DeleteManyAsync(new JobFilter()));
    }

    [When(@"^I query the ""([^""]+)"" jobs through IJobScheduler with a limit of (\d+)$")]
    public async Task WhenIQueryTheJobs(string name, int limit)
    {
        var scheduler = (await context.EnsureStartedAsync()).Scheduler;
        string? cursor = null;
        do
        {
            var page = await scheduler.QueryJobsAsync(new JobFilter { JobName = name }, cursor, limit);
            _pages.Add(page);
            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }

    [Then(@"^the call returns (\d+)$")]
    public void ThenTheCallReturns(int expected) => context.LastResult.ShouldBe(expected);

    [Then(@"^the (\d+) ""([^""]+)"" jobs are cancelled$")]
    public async Task ThenTheJobsAreCancelled(int count, string name)
    {
        var jobs = _jobs.Where(j => j.Name == name).ToList();
        jobs.Count.ShouldBe(count);
        foreach (var job in jobs)
        {
            ((await context.JobStorage.GetJobAsync(job.Id))?.State).ShouldBe(JobState.Cancelled);
        }
    }

    [Then(@"^""([^""]+)"" is still enqueued$")]
    public async Task ThenIsStillEnqueued(string name)
    {
        foreach (var job in _jobs.Where(j => j.Name == name))
        {
            ((await ReplaySteps.StorageOf(context).GetJobAsync(job.Id))?.State).ShouldBe(JobState.Enqueued);
        }
    }

    [Then(@"^the (\d+) jobs are cancelled$")]
    public async Task ThenTheJobsAreAllCancelled(int count)
    {
        _jobs.Count.ShouldBe(count);
        foreach (var job in _jobs)
        {
            ((await ReplaySteps.StorageOf(context).GetJobAsync(job.Id))?.State).ShouldBe(JobState.Cancelled);
        }
    }

    [Then(@"^the (\d+) jobs are still enqueued$")]
    public async Task ThenTheJobsAreStillEnqueued(int count)
    {
        _jobs.Count.ShouldBe(count);
        foreach (var job in _jobs)
        {
            ((await ReplaySteps.StorageOf(context).GetJobAsync(job.Id))?.State).ShouldBe(JobState.Enqueued);
        }
    }

    [Then(@"^each cancellation is recorded in the audit log$")]
    public async Task ThenEachCancellationIsAudited()
    {
        var cancelled = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Action = "cancel", Limit = 500 })).Items;
        var expected = new List<string>();
        foreach (var job in _jobs)
        {
            if ((await context.JobStorage.GetJobAsync(job.Id))?.State == JobState.Cancelled)
            {
                expected.Add(job.Id.ToString());
            }
        }

        cancelled.Select(e => e.Target).ShouldBe(expected, ignoreOrder: true);
        cancelled.ShouldAllBe(e => e.Source == "code" && e.Succeeded);
    }

    [Then(@"^only the ""([^""]+)"" job created at (\S+) is still stored$")]
    public async Task ThenOnlyTheJobCreatedAtIsStored(string name, string created)
    {
        var at = CronlynTestContext.ParseTime(created);
        foreach (var job in _jobs)
        {
            ((await context.JobStorage.GetJobAsync(job.Id)) is not null).ShouldBe(job.Name == name && job.CreatedAt == at, $"{job.Name} created at {job.CreatedAt:O}");
        }
    }

    [Then(@"^the first page has the (\d+) newest jobs and a cursor$")]
    public void ThenTheFirstPageHasTheNewestJobs(int count)
    {
        var first = _pages[0];
        first.Items.Select(j => j.Id).ShouldBe(_jobs.OrderByDescending(j => j.CreatedAt).Take(count).Select(j => j.Id));
        first.NextCursor.ShouldNotBeNull();
    }

    [Then(@"^following the cursors returns the (\d+) jobs once each, newest first$")]
    public void ThenFollowingTheCursorsReturnsEveryJob(int count)
    {
        var all = _pages.SelectMany(p => p.Items).Select(j => j.Id).ToList();
        all.Count.ShouldBe(count, string.Create(CultureInfo.InvariantCulture, $"{_pages.Count} pages"));
        all.ShouldBe(_jobs.OrderByDescending(j => j.CreatedAt).Select(j => j.Id));
    }
}
