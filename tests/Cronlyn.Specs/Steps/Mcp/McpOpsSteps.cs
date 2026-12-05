using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Cronlyn.Mcp;
using Cronlyn.Specs.Steps.Shared;
using Cronlyn.Storage;
using ModelContextProtocol.Protocol;

namespace Cronlyn.Specs.Steps.Mcp;

/// <summary>OPS on MCP: the tools that list job types, queues, nodes and health, and the ones that update, trigger, cancel and wait.</summary>
[Binding]
public sealed partial class McpOpsSteps(CronlynTestContext context, OpsState ops)
{
    // ------------------------------------------------------------ tools

    [Then(@"^the tools are (.+)$")]
    public void ThenTheToolsAre(string names)
    {
        var tools = context.ResultAs<IList<ModelContextProtocol.Client.McpClientTool>>();
        tools.Select(t => t.Name).Order(StringComparer.Ordinal).ShouldBe(Quoted(names).Order(StringComparer.Ordinal));
    }

    // ------------------------------------------------------------ list_jobs

    [Given(@"^""([^""]+)"" has been running on node ""([^""]+)"" since (\S+)$")]
    public async Task GivenHasBeenRunningOnNodeSince(string name, string node, string time)
    {
        var storage = ReplaySteps.StorageOf(context);
        var since = CronlynTestContext.ParseTime(time);
        context.EnsureJobRegistered(name);
        await storage.EnqueueAsync(new NewJob { Id = new JobId(Guid.CreateVersion7(since)), JobName = name, State = JobState.Enqueued, Queue = ReplaySteps.Held, CreatedAt = since, DueAt = since });
        (await storage.TryAcquireAsync(new AcquireRequest { NodeId = node, Queues = [ReplaySteps.Held], JobNames = [name], Now = since })).ShouldNotBeNull();
        await storage.HeartbeatAsync(new NodeInfo { NodeId = node, StartedAt = since }, context.Clock.GetUtcNow());
    }

    [When(@"^the agent calls ""([^""]+)"" with state ""([^""]+)""$")]
    public async Task WhenTheAgentCallsWithState(string tool, string state)
        => context.LastResult = await context.CallMcpToolAsync(tool, new Dictionary<string, object?> { ["state"] = state });

    [Then(@"^the response lists only ""([^""]+)"", with its start time (\S+) and the node ""([^""]+)""$")]
    public void ThenTheResponseListsOnly(string name, string time, string node)
    {
        var item = Structured()["items"]!.AsArray().ShouldHaveSingleItem()!.AsObject();
        (item["name"]!.GetValue<string>(), item["startedAt"]!.GetValue<DateTimeOffset>(), item["nodeId"]!.GetValue<string>())
            .ShouldBe((name, CronlynTestContext.ParseTime(time), node));
    }

    // ------------------------------------------------------------ cancel_job, cancel_jobs

    [Then(@"^the response has the result ""([^""]+)""$")]
    public void ThenTheResponseHasTheResult(string result) => Structured()["result"]!.GetValue<string>().ShouldBe(result);

    [Then(@"^""([^""]+)"" is cancelled within a second$")]
    public async Task ThenIsCancelledWithinASecond(string name)
    {
        context.Clock.Advance(TimeSpan.FromSeconds(1));
        await context.WaitUntilIdleAsync();
        (await context.FindLatestJobAsync(name)).ShouldNotBeNull().State.ShouldBe(JobState.Cancelled);
    }

    [Then(@"^the (\d+) ""([^""]+)"" jobs are cancelled and the response has no next cursor$")]
    public async Task ThenTheJobsAreCancelledAndNoCursor(int count, string name)
    {
        var response = Structured();
        response["jobIds"]!.AsArray().Count.ShouldBe(count);
        response["nextCursor"].ShouldBeNull();
        (await ReplaySteps.StorageOf(context).CountJobsAsync(new JobQuery { JobName = name, States = [JobState.Cancelled] })).ShouldBe(count);
    }

    // ------------------------------------------------------------ trigger_job and waits

    [Given(@"^""([^""]+)"" runs with cron ""([^""]+)"" and takes (\d+) seconds$")]
    public void GivenRunsWithCronAndTakes(string name, string cron, int seconds)
    {
        context.RegisterJob(name, job => job.RunOn(cron));
        context.Runs.SetBehaviour(name, run => run.BlockOn(Task.Delay(TimeSpan.FromSeconds(seconds), context.Clock, run.CancellationToken)));
    }

    [When(@"^the agent calls ""get_job"" for the triggered execution with waitSeconds=(\d+)$")]
    public Task WhenTheAgentWaitsForTheTriggeredExecution(int seconds)
        => WaitThroughMcpAsync(new JobId(Guid.Parse(Structured()["jobId"]!.GetValue<string>())), seconds);

    [When(@"^the agent calls ""get_job"" for ""([^""]+)"" with waitSeconds=(\d+)$")]
    public async Task WhenTheAgentCallsGetJobWithWait(string name, int seconds)
        => await WaitThroughMcpAsync((await context.FindLatestJobAsync(name)).ShouldNotBeNull().Id, seconds);

    private async Task WaitThroughMcpAsync(JobId id, int seconds)
    {
        context.LastJobId = id;
        await context.GetMcpClientAsync(); // connected before the wait starts, so the clock does not move while it connects
        await OpsSteps.WaitAsync(context, ops, TimeSpan.FromSeconds(seconds), async () =>
        {
            var result = await context.CallMcpToolAsync(McpToolNames.GetJob, new Dictionary<string, object?> { ["jobId"] = id.ToString(), ["waitSeconds"] = seconds });
            context.LastResult = result;
            var job = (await context.JobStorage.GetJobAsync(id)).ShouldNotBeNull();
            Structured(result)["state"]!.GetValue<string>().ShouldBe(job.State.ToString());
            return job;
        }, context.McpClock);
    }

    [Then(@"^the response arrives once the (?:execution|job) succeeds, with the state ""([^""]+)""$")]
    public void ThenTheResponseArrivesOnceItSucceeds(string state)
    {
        var job = ops.WaitResult.ShouldNotBeNull();
        job.State.ToString().ShouldBe(state);
        // A job another node runs is seen at the wait's next read, within a second after it finished.
        (ops.WaitEndedAt - job.FinishedAt!.Value).ShouldBeInRange(TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    // ------------------------------------------------------------ update_job

    [When(@"^the agent calls ""update_job"" for ""([^""]+)"" with runAt (\S+), the payload (\{.*\}) and dryRun=(true|false)$")]
    public Task WhenTheAgentUpdates(string name, string time, string payload, string dryRun)
        => UpdateAsync(name, time, JsonSerializer.Deserialize<JsonElement>(payload), dryRun == "true");

    [When(@"^the agent calls ""update_job"" for ""([^""]+)"" with runAt (\S+)$")]
    public Task WhenTheAgentMoves(string name, string time) => UpdateAsync(name, time, null, false);

    private async Task UpdateAsync(string name, string time, JsonElement? payload, bool dryRun)
    {
        var job = (await context.FindLatestJobAsync(name)).ShouldNotBeNull();
        var arguments = new Dictionary<string, object?> { ["jobId"] = job.Id.ToString(), ["runAt"] = time, ["dryRun"] = dryRun };
        if (payload is { } p)
        {
            arguments["payload"] = p;
        }

        context.LastResult = await context.CallMcpToolAsync(McpToolNames.UpdateJob, arguments);
    }

    [Then(@"^the response is valid and gives the due time (\S+)$")]
    public void ThenTheResponseIsValidAndGivesTheDueTime(string time)
    {
        var response = Structured();
        (response["valid"]!.GetValue<bool>(), response["dueAt"]!.GetValue<DateTimeOffset>()).ShouldBe((true, CronlynTestContext.ParseTime(time)));
    }

    // ------------------------------------------------------------ list_nodes

    [Then(@"^(?:the response|it) lists ""([^""]+)"" with role ""([^""]+)"", queues ""([^""]+)"" and (\d+) running jobs?$")]
    public void ThenTheResponseListsTheNode(string node, string role, string queues, int running)
    {
        var item = Structured()["items"]!.AsArray().Select(i => i!.AsObject()).Single(i => i["nodeId"]!.GetValue<string>() == node);
        item["roles"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe([role]);
        item["queues"]!.AsArray().Select(q => q!.GetValue<string>()).ShouldBe(queues.Split(", "));
        item["running"]!.GetValue<long>().ShouldBe(running);
    }

    // ------------------------------------------------------------ get_health

    [Given(@"^""([^""]+)"" has (\d+) dead-lettered jobs$")]
    public async Task GivenHasDeadLetteredJobs(string name, int count)
    {
        context.EnsureJobRegistered(name);
        for (var i = 0; i < count; i++)
        {
            await ReplaySteps.StoreHeldAsync(context, name, context.Clock.GetUtcNow().AddMinutes(-count + i), JobState.DeadLettered);
        }
    }

    [Given(@"^""([^""]+)"" requires a success within (\d+) days? and last succeeded (\d+) days ago$")]
    public async Task GivenRequiresASuccessWithin(string name, int window, int ago)
    {
        context.RegisterJob(name, job => job.RequireSuccessWithin(TimeSpan.FromDays(window)));
        var storage = ReplaySteps.StorageOf(context);
        var at = context.Clock.GetUtcNow().AddDays(-ago);
        await storage.EnqueueAsync(new NewJob { Id = new JobId(Guid.CreateVersion7(at)), JobName = name, State = JobState.Enqueued, Queue = ReplaySteps.Held, CreatedAt = at, DueAt = at });
        var lease = (await storage.TryAcquireAsync(new AcquireRequest { NodeId = "spec-node", Queues = [ReplaySteps.Held], JobNames = [name], Now = at })).ShouldNotBeNull();
        (await storage.CompleteAttemptAsync(lease, new AttemptCompletion { Outcome = AttemptOutcome.Succeeded, NewState = JobState.Succeeded, FinishedAt = at })).ShouldBeTrue();
    }

    [Then(@"^the status is ""([^""]+)""$")]
    public async Task ThenTheStatusIs(string status) => (await context.LastJsonAsync())["status"]!.GetValue<string>().ShouldBe(status);

    [Then(@"^the items are, in this order:$")]
    public async Task ThenTheItemsAreInThisOrder(DataTable table)
    {
        var items = (await context.LastJsonAsync())["items"]!.AsArray().Select(i => i!.AsObject()).ToList();
        items.Select(i => (i["kind"]!.GetValue<string>(), i["target"]!.GetValue<string>()))
            .ShouldBe(table.Rows.Select(r => (r["kind"], r["target"])));
        for (var i = 0; i < items.Count; i++)
        {
            items[i]["message"]!.GetValue<string>().ShouldContain(table.Rows[i]["message contains"], Case.Sensitive);
        }
    }

    // ------------------------------------------------------------ list_job_types

    [Given(@"^""([^""]+)"" takes a payload with a string ""text"" and an integer ""userId""$")]
    public void GivenTakesAReminderPayload(string name)
        => context.McpCronlynConfiguration.Add(cronlyn => cronlyn.AddJob<SendReminderJob, ReminderPayload>(name));

    [Then(@"^""([^""]+)"" is listed as exposed with a JSON schema requiring ""([^""]+)"" as a string and ""([^""]+)"" as an integer$")]
    public void ThenIsListedWithASchema(string name, string text, string number)
    {
        var type = JobType(name);
        type["exposed"]!.GetValue<bool>().ShouldBeTrue();
        var schema = type["payloadSchema"]!.AsObject();
        schema["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe([text, number], ignoreOrder: true);
        Types(schema["properties"]![text]!).ShouldContain("string");
        Types(schema["properties"]![number]!).ShouldContain("integer");
    }

    private static List<string> Types(JsonNode property) => property["type"] is JsonArray many ? [.. many.Select(t => t!.GetValue<string>())] : [property["type"]!.GetValue<string>()];

    // ------------------------------------------------------------ pause_job with a reason

    [When(@"^the agent calls ""pause_job"" for ""([^""]+)"" with the reason ""([^""]+)""$")]
    public async Task WhenTheAgentPausesWithAReason(string name, string reason)
    {
        if (!context.RegisteredJobNames.Contains(name))
        {
            context.RegisterJob(name, job => job.RunOn("0 1 * * *"));
        }

        await context.EnsureStartedAsync(); // the nodes seed the recurring job
        ops.PauseReason = reason;
        context.LastResult = await context.CallMcpToolAsync(McpToolNames.PauseJob, new Dictionary<string, object?> { ["name"] = name, ["reason"] = reason });
        Structured(); // the pause succeeded
    }

    [Then(@"^the schedule ""([^""]+)"" is listed as paused with the reason ""([^""]+)""$")]
    public void ThenTheScheduleIsListedAsPaused(string name, string reason)
    {
        var schedule = JobType(name)["schedules"]!.AsArray().ShouldHaveSingleItem()!.AsObject();
        (schedule["isPaused"]!.GetValue<bool>(), schedule["pauseReason"]!.GetValue<string>(), schedule["pausedBy"]!.GetValue<string>())
            .ShouldBe((true, reason, CronlynTestContext.McpAgentName));
    }

    // ------------------------------------------------------------ helpers

    private JsonObject JobType(string name)
        => Structured()["items"]!.AsArray().Select(i => i!.AsObject()).Single(i => i["name"]!.GetValue<string>() == name);

    private JsonObject Structured() => Structured(context.ResultAs<CallToolResult>());

    private static JsonObject Structured(CallToolResult result)
    {
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
        result.IsError.ShouldNotBe(true, text);
        return JsonNode.Parse(result.StructuredContent?.GetRawText() ?? text)!.AsObject();
    }

    private static List<string> Quoted(string text) => [.. QuotedPattern().Matches(text).Select(m => m.Groups[1].Value)];

    [GeneratedRegex(@"""([^""]+)""")]
    private static partial Regex QuotedPattern();
}

/// <summary>A payload with a string and an integer, both required, for the schema <c>list_job_types</c> describes.</summary>
public sealed class ReminderPayload
{
    /// <summary>The reminder's text.</summary>
    [JsonPropertyName("text")]
    public required string Text { get; init; }

    /// <summary>Whom to remind.</summary>
    [JsonPropertyName("userId")]
    public required int UserId { get; init; }
}

/// <summary>A job that takes <see cref="ReminderPayload"/>.</summary>
public sealed class SendReminderJob : IJob<ReminderPayload>
{
    /// <inheritdoc />
    public Task ExecuteAsync(ReminderPayload payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
