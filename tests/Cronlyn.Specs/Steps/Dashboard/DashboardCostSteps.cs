using Bunit;
using Cronlyn.Dashboard.Internal;
using Cronlyn.Dashboard.Internal.Pages;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>Dashboard.feature, "See the LLM cost of an execution and of the day": the operator works through bUnit.</summary>
[Binding]
public sealed class DashboardCostSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private readonly List<JobId> _executions = [];

    [Given(@"^""([^""]+)"" has run (\d+) times today, using (\d+) input tokens and (\d+) output tokens each time$")]
    public async Task GivenTheLlmJobHasRun(string name, int times, int input, int output)
    {
        name.ShouldBe(CronlynTestContext.SummarizeTicketJobName);
        context.RegisterSummarizeTicket();
        context.ChatClient!.Default = (_, _) => ScriptedChatClient.Respond(CronlynTestContext.ValidSummaryJson, input, output);
        for (var i = 0; i < times; i++)
        {
            _executions.Add(await context.EnqueueTicketAsync());
        }

        await context.WaitUntilIdleAsync();
        foreach (var id in _executions)
        {
            (await context.GetJobOrThrowAsync(id)).State.ShouldBe(JobState.Succeeded);
        }
    }

    [When(@"^an operator opens the dashboard$")]
    public Task WhenAnOperatorOpensTheDashboard() => dashboard.RenderAsync<Home>();

    [Then(@"^the dashboard shows ([\d.]+) EUR spent on LLM calls today$")]
    public void ThenTheDashboardShowsTodaysSpend(string amount)
        => dashboard.Page!.Find("[data-llm-spend-today]").TextContent.Trim().ShouldBe($"{amount} EUR");

    [Then(@"^the page of each of those executions shows its cost, ([\d.]+) EUR, and its tokens, (\d+) in and (\d+) out$")]
    public async Task ThenEachExecutionShowsItsCost(string cost, string input, string output)
    {
        _executions.Count.ShouldBeGreaterThan(0);
        foreach (var id in _executions)
        {
            var page = await dashboard.RenderAsync<ExecutionSheet>((nameof(ExecutionSheet.Id), id.ToString()));
            page.Find("[data-llm-cost]").TextContent.Trim().ShouldBe($"{cost} EUR");
            var tokens = page.Find("[data-llm-tokens]");
            (tokens.GetAttribute("data-input"), tokens.GetAttribute("data-output")).ShouldBe((input, output));
        }
    }
}
