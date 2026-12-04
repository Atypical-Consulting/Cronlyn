using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cronlyn.Mcp;
using Cronlyn.Storage;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Cronlyn.Specs.Steps.Mcp;

/// <summary>MCP work package: MCPServer. The endpoint is hosted in-process and called with the official MCP client. See STEPS.md.</summary>
[Binding]
public sealed partial class McpSteps(CronlynTestContext context)
{
    [AfterScenario]
    public Task DisposeMcpAsync() => context.DisposeMcpAsync();

    [Given(@"^the MCP endpoint is mapped at ""([^""]+)""$")]
    public void GivenTheMcpEndpointIsMappedAt(string pattern) => context.McpPattern = pattern;

    [Given(@"^the MCP server is configured with default permissions$")]
    public void GivenDefaultPermissions()
    {
        // No GrantWrite/GrantDelete: the refusal must come from the default configuration, so the agent even carries the write claim.
        context.McpDefaultPermissions = true;
        context.AgentPermissions.Add(McpPermissions.Write);
    }

    [Given(@"^the MCP server exposes job types (.+) only$")]
    public void GivenTheMcpServerExposesJobTypes(string names) => context.McpExposedJobs = Quoted(names);

    [Given(@"^there are (\d+) jobs$")]
    public async Task GivenThereAreJobs(int count)
    {
        var storage = context.Storage is null ? context.SharedInMemoryStorage : (await context.EnsureStartedAsync()).Storage;
        var now = context.Clock.GetUtcNow();
        for (var i = 0; i < count; i++)
        {
            await storage.EnqueueAsync(new NewJob
            {
                Id = JobId.New(context.Clock),
                JobName = $"bulk-job-{i % 10}",
                State = JobState.Scheduled,
                CreatedAt = now,
                DueAt = now.AddMinutes(1 + i % 60),
                Payload = """{"customerId":"c-42","note":"a payload the agent does not need"}""",
            });
        }
    }

    [When(@"^an MCP client lists the tools$")]
    public async Task WhenAnMcpClientListsTheTools()
        => context.LastResult = await (await context.GetMcpClientAsync()).ListToolsAsync();

    [When(@"^a client sends an MCP request without valid credentials$")]
    public async Task WhenAClientSendsAnMcpRequestWithoutValidCredentials()
    {
        using var http = await context.CreateMcpHttpClientAsync(token: "not-a-valid-token");
        using var request = new HttpRequestMessage(HttpMethod.Post, context.McpPattern)
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        context.LastResult = await http.SendAsync(request);
    }

    [When(@"^the agent calls ""([^""]+)""$")]
    public async Task WhenTheAgentCalls(string tool)
    {
        Dictionary<string, object?> arguments = tool switch
        {
            McpToolNames.ListJobs => [],
            McpToolNames.PauseJob => new() { ["name"] = "nightly-report" },
            McpToolNames.ScheduleJob => new() { ["jobName"] = "send-reminder" },
            _ => new() { ["jobId"] = Guid.NewGuid().ToString("N") },
        };
        context.LastResult = await context.CallMcpToolAsync(tool, arguments);
    }

    [When(@"^the agent calls ""([^""]+)"" for ""([^""]+)""$")]
    public async Task WhenTheAgentCallsFor(string tool, string jobName)
    {
        Dictionary<string, object?> arguments;
        switch (tool)
        {
            case McpToolNames.ScheduleJob:
                RegisterBeforeTheHostStarts(jobName);
                arguments = new() { ["jobName"] = jobName };
                break;
            case McpToolNames.PauseJob:
                if (!context.RegisteredJobNames.Contains(jobName))
                {
                    context.RegisterJob(jobName, job => job.RunOn("0 1 * * *"));
                }

                await context.EnsureStartedAsync(); // the nodes seed the recurring job
                arguments = new() { ["name"] = jobName };
                break;
            default:
                var job = await context.FindLatestJobAsync(jobName) ?? throw new InvalidOperationException($"No job named '{jobName}'.");
                arguments = new() { ["jobId"] = job.Id.ToString() };
                break;
        }

        context.LastResult = await context.CallMcpToolAsync(tool, arguments);
    }

    [When(@"^the agent calls ""schedule_job"" for ""([^""]+)"" with the cron ""([^""]+)"" and dryRun=(true|false)$")]
    public async Task WhenTheAgentSchedulesWithCron(string jobName, string cron, bool dryRun)
    {
        RegisterBeforeTheHostStarts(jobName);
        context.LastResult = await context.CallMcpToolAsync(
            McpToolNames.ScheduleJob, new Dictionary<string, object?> { ["jobName"] = jobName, ["cron"] = cron, ["dryRun"] = dryRun });
    }

    [Then(@"^the tools include (.+)$")]
    public void ThenTheToolsInclude(string names)
    {
        var tools = context.ResultAs<IList<McpClientTool>>().Select(t => t.Name).ToHashSet();
        Assert.All(Quoted(names), name => Assert.Contains(name, tools));
    }

    [Then(@"^each tool has a JSON schema for its input and its output$")]
    public void ThenEachToolHasAJsonSchemaForItsInputAndItsOutput()
    {
        Assert.All(context.ResultAs<IList<McpClientTool>>(), tool =>
        {
            Assert.Equal("object", tool.ProtocolTool.InputSchema.GetProperty("type").GetString());
            Assert.True(tool.ProtocolTool.OutputSchema is { ValueKind: JsonValueKind.Object } output && output.GetProperty("type").GetString() == "object",
                $"{tool.Name} has no output schema.");
        });
    }

    [Then(@"^the call is refused with code ""([^""]+)""$")]
    public void ThenTheCallIsRefusedWithCode(string code)
    {
        var result = context.ResultAs<CallToolResult>();
        Assert.True(result.IsError is true, $"The call was not refused: {Text(result)}");
        Assert.Equal(code, Error(result)["code"]?.GetValue<string>());
    }

    [Then(@"^the error names the permission ""([^""]+)""$")]
    public void ThenTheErrorNamesThePermission(string permission)
        => Assert.Contains(permission, Error(context.ResultAs<CallToolResult>())["message"]?.GetValue<string>());

    [Then(@"^the request is refused with HTTP (\d+)$")]
    public void ThenTheRequestIsRefusedWithHttp(int status)
        => Assert.Equal((HttpStatusCode)status, context.ResultAs<HttpResponseMessage>().StatusCode);

    [Then(@"^nothing is scheduled$")]
    public async Task ThenNothingIsScheduled()
    {
        var result = context.ResultAs<CallToolResult>();
        Assert.True(result.IsError is not true, Text(result));
        var name = LastArguments["jobName"]!.GetValue<string>();
        var storage = context.IsStarted ? context.JobStorage : context.SharedInMemoryStorage;
        Assert.Null(await storage.GetRecurringJobAsync(name));
        Assert.Empty((await storage.QueryJobsAsync(new JobQuery { JobName = name, Limit = 1 })).Items);
    }

    [Then(@"^the response lists the next (\d+) occurrences and the validation result$")]
    public void ThenTheResponseListsTheNextOccurrences(int count)
    {
        var response = Structured(context.ResultAs<CallToolResult>());
        Assert.True(response["dryRun"]!.GetValue<bool>());
        Assert.True(response["valid"]!.GetValue<bool>(), response.ToJsonString());
        Assert.Empty(response["errors"]!.AsArray());

        // "0 9 * * 1-5" from Friday 2026-12-04 10:00 UTC: the next five weekdays at 09:00.
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero), context.Clock.GetUtcNow());
        var occurrences = response["nextOccurrences"]!.AsArray().Select(o => o!.GetValue<DateTimeOffset>()).ToList();
        DateTimeOffset[] expected = [.. new[] { 7, 8, 9, 10, 11 }.Select(day => new DateTimeOffset(2026, 12, day, 9, 0, 0, TimeSpan.Zero))];
        Assert.Equal(count, expected.Length);
        Assert.Equal(expected, occurrences);
    }

    [Then(@"^the audit log records the authenticated caller's identity, the tool, the arguments and the result$")]
    public async Task ThenTheAuditLogRecordsTheCall()
    {
        var result = context.ResultAs<CallToolResult>();
        Assert.True(result.IsError is not true, Text(result));
        var name = LastArguments["name"]!.GetValue<string>();

        var audit = await context.JobStorage.QueryAuditAsync(new AuditQuery { Target = name });
        var entry = Assert.Single(audit.Items, e => e.Source == "mcp" && e.Action == McpToolNames.PauseJob);
        Assert.Equal(CronlynTestContext.McpAgentName, entry.Actor);
        Assert.Equal(name, JsonNode.Parse(entry.Arguments!)!["name"]!.GetValue<string>());
        Assert.True(entry.Succeeded);
        Assert.False(string.IsNullOrEmpty(entry.Result));
    }

    [Then(@"^at most (\d+) items are returned with a cursor for the next page$")]
    public void ThenAtMostItemsAreReturnedWithACursor(int max)
    {
        var page = Structured(context.ResultAs<CallToolResult>());
        Assert.InRange(page["items"]!.AsArray().Count, 1, max);
        Assert.False(string.IsNullOrEmpty(page["nextCursor"]?.GetValue<string>()), "No cursor for the next page.");
    }

    [Then(@"^each item contains only the job id, name, state and next run time$")]
    public void ThenEachItemContainsOnlyTheJobIdNameStateAndNextRunTime()
    {
        // Every seeded job is scheduled, so each one has a next run time.
        string[] expected = ["id", "name", "state", "nextRunAt"];
        Assert.All(Structured(context.ResultAs<CallToolResult>())["items"]!.AsArray(), item =>
        {
            var job = item!.AsObject();
            Assert.Equal(expected.Order(StringComparer.Ordinal), job.Select(p => p.Key).Order(StringComparer.Ordinal));
            Assert.Equal(JobState.Scheduled.ToString(), job["state"]!.GetValue<string>());
            Assert.StartsWith("bulk-job-", job["name"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.True(job["nextRunAt"]!.GetValue<DateTimeOffset>() > context.Clock.GetUtcNow());
        });
    }

    [Then(@"^the response has the state ""([^""]+)"" and (\d+) attempts, each with its exception$")]
    public void ThenTheResponseHasTheStateAndAttempts(string state, int count)
    {
        var job = Structured(context.ResultAs<CallToolResult>());
        job["state"]!.GetValue<string>().ShouldBe(state);
        var attempts = job["attempts"]!.AsArray();
        attempts.Count.ShouldBe(count);
        attempts.ShouldAllBe(a => !string.IsNullOrEmpty((string?)a!["exceptionType"]));
    }

    /// <summary>Writes a job and its log lines through the storage SPI (the job is never claimed: it is due in a year).</summary>
    [Given(@"^the execution of ""([^""]+)"" wrote (\d+) log lines$")]
    public async Task GivenTheExecutionWroteLogLines(string name, int count)
    {
        var storage = context.Storage is null ? context.SharedInMemoryStorage : (await context.EnsureStartedAsync()).Storage;
        var now = context.Clock.GetUtcNow();
        var id = JobId.New(context.Clock);
        await storage.EnqueueAsync(new NewJob { Id = id, JobName = name, State = JobState.Scheduled, CreatedAt = now, DueAt = now.AddYears(1) });
        await storage.AppendLogsAsync([.. Enumerable.Range(0, count).Select(i => new ExecutionLogEntry
        {
            JobId = id, Attempt = 1, Timestamp = now.AddMilliseconds(i), Message = $"line {i}",
        })]);
        await context.EnsureStartedAsync(); // "the agent calls ... for <name>" finds the job through a node
    }

    [Then(@"^at most (\d+) log lines are returned with a cursor for the next page$")]
    public void ThenAtMostLogLinesAreReturnedWithACursor(int max)
    {
        var page = Structured(context.ResultAs<CallToolResult>());
        page["lines"]!.AsArray().Count.ShouldBeInRange(1, max);
        page["nextCursor"]?.GetValue<string>().ShouldNotBeNullOrEmpty("No cursor for the next page.");
        _logLines.AddRange(page["lines"]!.AsArray().Select(l => (string)l!["message"]!));
        _logCursor = page["nextCursor"]!.GetValue<string>();
    }

    [When(@"^the agent follows the cursor to the last page$")]
    public async Task WhenTheAgentFollowsTheCursor()
    {
        var jobId = LastArguments["jobId"]!.GetValue<string>();
        while (_logCursor is not null)
        {
            var page = Structured(await context.CallMcpToolAsync(
                McpToolNames.GetExecutionLogs, new Dictionary<string, object?> { ["jobId"] = jobId, ["cursor"] = _logCursor }));
            _logLines.AddRange(page["lines"]!.AsArray().Select(l => (string)l!["message"]!));
            _logCursor = page["nextCursor"]?.GetValue<string>();
        }
    }

    [Then(@"^the agent has read the (\d+) lines once each, oldest first$")]
    public void ThenTheAgentHasReadTheLines(int count)
        => _logLines.ShouldBe(Enumerable.Range(0, count).Select(i => $"line {i}"));

    private readonly List<string> _logLines = [];
    private string? _logCursor;

    /// <summary>The job must be registered in the MCP host (and the nodes) before they start.</summary>
    private void RegisterBeforeTheHostStarts(string jobName)
    {
        if (!context.IsStarted)
        {
            context.EnsureJobRegistered(jobName);
        }
    }

    private static List<string> Quoted(string text) => [.. QuotedPattern().Matches(text).Select(m => m.Groups[1].Value)];

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    private static JsonObject Structured(CallToolResult result)
    {
        Assert.True(result.IsError is not true, Text(result));
        return JsonNode.Parse(result.StructuredContent?.GetRawText() ?? Text(result))!.AsObject();
    }

    private static JsonObject Error(CallToolResult result)
    {
        Assert.True(result.IsError is true);
        try
        {
            return JsonNode.Parse(result.StructuredContent?.GetRawText() ?? Text(result))!.AsObject();
        }
        catch (JsonException)
        {
            throw new Xunit.Sdk.XunitException($"The error carries no code: {Text(result)}");
        }
    }

    private JsonObject LastArguments => context.LastMcpArguments ?? throw new InvalidOperationException("No MCP call in this scenario.");

    [GeneratedRegex(@"""([^""]+)""")]
    private static partial Regex QuotedPattern();
}
