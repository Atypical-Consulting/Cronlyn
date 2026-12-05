using Bunit;
using Cronlyn.Dashboard.Internal;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// Dashboard.feature, "See the LLM cost of an execution and of the day", and the LLM jobs DashboardLlmUsage.feature runs: the operator
/// works through bUnit.
/// </summary>
[Binding]
public sealed class DashboardCostSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private readonly List<JobId> _executions = [];

    [Given(@"^""([^""]+)"" has run (\d+) times? today, using (\d+) input tokens and (\d+) output tokens each time$")]
    [When(@"^""([^""]+)"" has run (\d+) times? today, using (\d+) input tokens and (\d+) output tokens each time$")]
    public Task GivenTheLlmJobHasRun(string name, int times, int input, int output)
        => RunAsync(name, times, CronlynTestContext.ValidSummaryJson, input, output, JobState.Succeeded);

    /// <summary>Every answer is invalid: the job calls again until its token budget stops it, and is dead-lettered.</summary>
    [Given(@"^""([^""]+)"" has run (\d+) times? today with an answer that does not match its schema, using (\d+) input tokens and (\d+) output tokens$")]
    public Task GivenTheLlmJobHasRunWithAnInvalidAnswer(string name, int times, int input, int output)
        => RunAsync(name, times, "not json", input, output, JobState.DeadLettered);

    /// <summary>The exact amount, in the title of the LLM usage page's Spend today tile.</summary>
    [Then(@"^the dashboard shows ([\d.]+) EUR spent on LLM calls today$")]
    public void ThenTheDashboardShowsTodaysSpend(string amount)
        => dashboard.Page!.Find("[data-llm-spend-today]").GetAttribute("title").ShouldBe($"{amount} EUR");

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

    /// <summary>Runs "summarize-ticket" or "classify-feedback" <paramref name="times"/> times on the nodes, each call answering <paramref name="answer"/> with these token counts.</summary>
    private async Task RunAsync(string name, int times, string answer, int input, int output, JobState expected)
    {
        var feedback = name == CronlynTestContext.ClassifyFeedbackJobName;
        if (!feedback)
        {
            name.ShouldBe(CronlynTestContext.SummarizeTicketJobName);
            context.RegisterSummarizeTicket();
        }

        context.ChatClient!.Default = (_, _) => ScriptedChatClient.Respond(answer, input, output);
        var ran = new List<JobId>();
        for (var i = 0; i < times; i++)
        {
            ran.Add(feedback ? await context.EnqueueFeedbackAsync() : await context.EnqueueTicketAsync());
        }

        await context.WaitUntilIdleAsync();
        foreach (var id in ran)
        {
            (await context.GetJobOrThrowAsync(id)).State.ShouldBe(expected);
        }

        if (!feedback)
        {
            _executions.AddRange(ran);
        }
    }
}
