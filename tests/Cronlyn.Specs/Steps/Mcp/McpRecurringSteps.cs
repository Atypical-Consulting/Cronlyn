using System.Text.Json.Nodes;
using Cronlyn.Mcp;
using ModelContextProtocol.Protocol;

namespace Cronlyn.Specs.Steps.Mcp;

/// <summary>MCPServer.feature: <c>list_recurring_jobs</c> and <c>remove_recurring_job</c>.</summary>
[Binding]
public sealed class McpRecurringSteps(CronlynTestContext context)
{
    [When(@"^the agent calls ""remove_recurring_job"" for ""([^""]+)"" with dryRun=true$")]
    public async Task WhenTheAgentRemovesWithADryRun(string name)
    {
        await context.EnsureStartedAsync();
        context.LastResult = await context.CallMcpToolAsync(McpToolNames.RemoveRecurringJob, new Dictionary<string, object?> { ["name"] = name, ["dryRun"] = true });
        var result = Structured();
        (result["dryRun"]!.GetValue<bool>(), result["valid"]!.GetValue<bool>()).ShouldBe((true, true), result.ToJsonString());
    }

    [Then(@"^the response lists these recurring jobs, and no next cursor:$")]
    public void ThenTheResponseListsTheseRecurringJobs(DataTable table)
    {
        var response = Structured();
        response["nextCursor"].ShouldBeNull();
        var items = response["items"]!.AsArray();
        items.Count.ShouldBe(table.Rows.Count);
        foreach (var (row, item) in table.Rows.Zip(items))
        {
            (item!["name"]!.GetValue<string>(), item["jobName"]!.GetValue<string>(), item["source"]!.GetValue<string>()).ShouldBe((row["name"], row["job"], row["source"]));
            Engine.ScheduleMath.FromJson(item["schedule"]!.ToJsonString()).ShouldBe(Engine.ScheduleMath.FromJson(row["schedule"]));
            item["nextDueAt"]!.GetValue<DateTimeOffset>().ShouldBe(CronlynTestContext.ParseTime(row["next due"]));
            item["isPaused"]!.GetValue<bool>().ShouldBe(bool.Parse(row["paused"]));
            (item["pauseReason"]?.GetValue<string>()).ShouldBe(row["reason"].Length == 0 ? null : row["reason"]);
        }
    }

    private JsonObject Structured()
    {
        var result = context.ResultAs<CallToolResult>();
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        result.IsError.ShouldNotBe(true, text);
        return JsonNode.Parse(result.StructuredContent?.GetRawText() ?? text)!.AsObject();
    }
}
