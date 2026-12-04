using Bunit;
using Reqnroll;
using Shouldly;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>Delete asks first, in the page: the first click only opens the confirmation.</summary>
[Binding]
public sealed class DashboardDeleteSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    [Then(@"^the execution is still stored and the page asks ""([^""]+)"" or ""([^""]+)""$")]
    public async Task ThenTheExecutionIsStillStoredAndThePageAsks(string confirm, string keep)
    {
        (await context.JobStorage.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull();
        var buttons = dashboard.Page!.FindAll(".confirm button").Select(b => b.TextContent.Trim()).ToList();
        buttons.ShouldBe([confirm, keep]);
    }

    [Then(@"^the execution is no longer stored$")]
    public async Task ThenTheExecutionIsNoLongerStored()
        => (await context.JobStorage.GetJobAsync(context.LastJobId!.Value)).ShouldBeNull();
}
