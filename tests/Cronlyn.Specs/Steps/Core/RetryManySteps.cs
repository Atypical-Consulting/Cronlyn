using Cronlyn.Specs.Steps.Shared;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE: ExecutionAndReliability.feature, bulk replay through <see cref="IJobScheduler.RetryManyAsync"/>.</summary>
[Binding]
public sealed class RetryManySteps(CronlynTestContext context, BulkRetryState state)
{
    [When(@"^I retry the dead-lettered ""([^""]+)"" jobs created between (\d\d:\d\d) and (\d\d:\d\d) through IJobScheduler$")]
    public async Task WhenIRetryTheDeadLetteredJobs(string name, string from, string to)
    {
        var filter = (name, BulkRetryState.Today(context, from), BulkRetryState.Today(context, to));
        state.Filter = filter;
        var replayed = await context.Scheduler.RetryManyAsync(new RetryFilter
        {
            JobName = name,
            CreatedAtOrAfter = filter.Item2,
            CreatedBefore = filter.Item3,
        });
        replayed.ShouldBe(state.Matching.Count);
    }
}
