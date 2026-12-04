using System.Globalization;
using Cronlyn.AI;
using Cronlyn.Engine;

namespace Cronlyn.Specs.Steps.AI;

/// <summary>LLMJobs.feature, "Record the estimated cost of each call"; the price step is shared with Dashboard.feature.</summary>
[Binding]
public sealed class LlmCostSteps(CronlynTestContext context)
{
    [Given(@"^the model alias ""([^""]+)"" costs ([\d.]+) EUR per million input tokens and ([\d.]+) EUR per million output tokens$")]
    public void GivenTheModelCosts(string alias, string input, string output)
    {
        if (alias == "default")
        {
            context.EnsureDefaultChatClient();
        }

        var price = new ModelPrice(decimal.Parse(input, CultureInfo.InvariantCulture), decimal.Parse(output, CultureInfo.InvariantCulture), "EUR");
        context.ConfigureAI(ai => ai.Models[alias].Price = price);
    }

    [Then(@"^the attempt's metadata records an estimated cost of ""([^""]+)"" ""([^""]+)""$")]
    public async Task ThenTheAttemptRecordsItsCost(string cost, string currency)
    {
        await context.WaitUntilIdleAsync();
        var attempt = (await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value)).ShouldHaveSingleItem();
        (attempt.Metadata["llm.cost"], attempt.Metadata["llm.currency"]).ShouldBe((cost, currency));
    }

    [Then(@"^today's LLM spend is ([\d.]+) EUR$")]
    public async Task ThenTodaysSpendIs(string amount)
        => (await LlmSpend.ReadAsync(context.JobStorage, context.Clock.GetUtcNow()))
            .ShouldBe([("EUR", decimal.Parse(amount, CultureInfo.InvariantCulture))]);
}
