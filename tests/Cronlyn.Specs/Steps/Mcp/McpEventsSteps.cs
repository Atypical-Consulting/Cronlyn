using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Mcp;
using Cronlyn.Storage;
using ModelContextProtocol.Protocol;

namespace Cronlyn.Specs.Steps.Mcp;

/// <summary>EVENTS work package, MCP part (MCPServer.feature): tags on list_jobs, get_job, schedule_job and retry_jobs, and run reports in get_job.</summary>
[Binding]
public sealed class McpEventsSteps(CronlynTestContext context)
{
    private IJobStorage Storage => context.IsStarted ? context.JobStorage : context.SharedInMemoryStorage;

    [Given(@"^the agent has ""([^""]+)"" and ""([^""]+)""$")]
    public void GivenTheAgentHas(string permission, string other)
    {
        context.AgentPermissions.Add(permission);
        context.AgentPermissions.Add(other);
    }

    /// <summary>
    /// The MCP host puts its jobs in a queue no node takes jobs from (the nodes register it in the default queue), so a scheduled job stays as
    /// the scenario leaves it once the nodes start.
    /// </summary>
    [Given(@"^the job type ""([^""]+)"" is exposed to (?:MCP|the HTTP API)$")]
    public void GivenTheJobTypeIsExposed(string name)
    {
        context.EnsureJobRegistered(name);
        context.McpJobConfiguration[name] = job => job.Queue = Shared.ReplaySteps.Held;
        context.McpExposedJobs?.Add(name); // null: every registered job is exposed
    }

    [When(@"^the agent calls ""([^""]+)"" with the tags (\{.*\})$")]
    public async Task WhenTheAgentCallsWithTheTags(string tool, string tags)
        => context.LastResult = await context.CallMcpToolAsync(tool, new Dictionary<string, object?> { ["tags"] = JsonSerializer.Deserialize<JsonElement>(tags) });

    [When(@"^the agent calls ""schedule_job"" for ""([^""]+)"" with the tags (\{.*\})$")]
    public async Task WhenTheAgentSchedulesWithTheTags(string name, string tags)
    {
        var result = await context.CallMcpToolAsync(McpToolNames.ScheduleJob, new Dictionary<string, object?>
        {
            ["jobName"] = name,
            ["tags"] = JsonSerializer.Deserialize<JsonElement>(tags),
        });
        context.LastResult = result;
        context.LastJobId = JobId.Parse(Structured(result)["jobId"]!.GetValue<string>(), CultureInfo.InvariantCulture);
    }

    [When(@"^that job is dead-lettered and the agent calls ""retry_jobs"" with the tags (\{.*\})$")]
    public async Task WhenThatJobIsDeadLetteredAndTheAgentRetries(string tags)
    {
        await WhenThatJobIsDeadLettered();
        await WhenTheAgentCallsWithTheTags(McpToolNames.RetryJobs, tags);
    }

    [When(@"^that job is dead-lettered$")]
    public async Task WhenThatJobIsDeadLettered()
    {
        // No node takes the job's queue: one attempt is claimed and failed through the storage SPI.
        var job = (await Storage.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull();
        var now = context.Clock.GetUtcNow();
        var lease = (await Storage.TryAcquireAsync(new AcquireRequest { NodeId = "spec-node", Queues = [job.Queue], JobNames = [job.JobName], Now = now })).ShouldNotBeNull($"{job.State} {job.Queue} {job.DueAt:O} {now:O}");
        lease.Job.Id.ShouldBe(job.Id);
        (await Storage.CompleteAttemptAsync(lease, new AttemptCompletion { Outcome = AttemptOutcome.Failed, NewState = JobState.DeadLettered, FinishedAt = now })).ShouldBeTrue();
        context.Clock.Advance(TimeSpan.FromSeconds(1));
    }

    [When(@"^the agent calls ""([^""]+)"" for that execution$")]
    public async Task WhenTheAgentCallsForThatExecution(string tool)
        => context.LastResult = await context.CallMcpToolAsync(tool, new Dictionary<string, object?> { ["jobId"] = context.LastJobId!.Value.ToString() });

    [Then(@"^exactly (\d+) items? (?:is|are) returned, the ""([^""]+)"" job tagged ""([^""]+)"" = ""([^""]+)""$")]
    public async Task ThenExactlyItemsAreReturned(int count, string name, string key, string value)
    {
        var items = (await context.LastJsonAsync())["items"]!.AsArray();
        items.Count.ShouldBe(count);
        var item = items.ShouldHaveSingleItem()!;
        item["name"]!.GetValue<string>().ShouldBe(name);
        var job = (await Storage.GetJobAsync(JobId.Parse(item["id"]!.GetValue<string>(), CultureInfo.InvariantCulture))).ShouldNotBeNull();
        job.Tags.GetValueOrDefault(key).ShouldBe(value);
        context.LastJobId = job.Id;
    }

    [Then(@"^the result has the tags (\{.*\})$")]
    public async Task ThenTheResultHasTheTags(string tags)
        => (await context.LastJsonAsync())["tags"]!.ToJsonString().ShouldBe(JsonNode.Parse(tags)!.ToJsonString());

    [Then(@"^its attempt (\d+) has the summary ""([^""]+)"" and the metrics (\{.*\})$")]
    public async Task ThenItsAttemptHasTheRunReport(int number, string summary, string metrics)
    {
        var attempt = (await context.LastJsonAsync())["attempts"]!.AsArray().Single(a => a!["number"]!.GetValue<int>() == number)!;
        attempt["summary"]!.GetValue<string>().ShouldBe(summary);
        attempt["metrics"]!.AsObject().ToDictionary(m => m.Key, m => m.Value!.GetValue<double>())
            .ShouldBe(JsonSerializer.Deserialize<Dictionary<string, double>>(metrics)!, ignoreOrder: true);
    }

    [Then(@"^(\d+) jobs? (?:is|are) replayed$")]
    public async Task ThenJobsAreReplayed(int count)
    {
        var ids = (await context.LastJsonAsync())["jobIds"]!.AsArray().Select(i => i!.GetValue<string>()).ToList();
        ids.Count.ShouldBe(count);
        ids.ShouldBe([context.LastJobId!.Value.ToString()]);
        ((await Storage.GetJobAsync(context.LastJobId.Value))?.State).ShouldBe(JobState.Enqueued);
    }

    private static JsonObject Structured(CallToolResult result)
    {
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        result.IsError.ShouldNotBe(true, text);
        return JsonNode.Parse(result.StructuredContent?.GetRawText() ?? text)!.AsObject();
    }
}
