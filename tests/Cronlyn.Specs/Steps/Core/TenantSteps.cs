using Cronlyn.Storage;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>ExecutionAndReliability.feature, tenant fairness: round-robin claims between the tenants of a queue.</summary>
[Binding]
public sealed class TenantSteps(CronlynTestContext context)
{
    private string _jobName = "";

    [Given(@"^one worker$")]
    public void GivenOneWorker() => context.CronlynConfiguration.Add(c => c.Node.Workers = 1);

    [Given(@"^tenant ""([^""]+)"" has (\d+) ""([^""]+)"" jobs waiting, all due before the (\d+) of tenant ""([^""]+)""$")]
    public async Task GivenTwoTenantsHaveJobsWaiting(string first, int firstCount, string jobName, int secondCount, string second)
    {
        _jobName = jobName;
        context.RegisterJob(jobName);
        // Stored before the node starts, every job of the first tenant due before those of the second: due order alone would run the first
        // tenant's jobs back to back, so only the round-robin can explain the interleaving.
        var now = context.Clock.GetUtcNow();
        var due = now.AddMinutes(-10);
        foreach (var tenant in Enumerable.Repeat(first, firstCount).Concat(Enumerable.Repeat(second, secondCount)))
        {
            due = due.AddSeconds(1);
            await context.SharedInMemoryStorage.EnqueueAsync(new NewJob
            {
                Id = JobId.New(context.Clock), JobName = jobName, State = JobState.Enqueued, CreatedAt = now, DueAt = due, Tenant = tenant,
            });
        }
    }

    [When(@"^the worker runs every waiting job$")]
    public Task WhenTheWorkerRunsEveryWaitingJob() => context.WaitUntilIdleAsync();

    [Then(@"^the jobs run for the tenants (.+) in this order$")]
    public async Task ThenTheJobsRunForTheTenantsInThisOrder(string list)
    {
        string[] expected = [.. list.Split('"').Where((_, i) => i % 2 == 1)];
        var tenants = new List<string?>();
        foreach (var run in context.Runs.Of(_jobName))
        {
            tenants.Add((await context.SharedInMemoryStorage.GetJobAsync(run.JobId))!.Tenant);
        }

        tenants.ShouldBe(expected);
    }
}
