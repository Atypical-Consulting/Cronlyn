using System.Globalization;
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
public sealed partial class McpSteps(CronlynTestContext context, Shared.BulkRetryState bulk)
{
    private static readonly string[] TargetArguments = ["jobId", "jobName", "name", "queue"];

    [AfterScenario]
    public Task DisposeMcpAsync() => context.DisposeMcpAsync();

    [Given(@"^the MCP endpoint is mapped at ""([^""]+)""$")]
    public void GivenTheMcpEndpointIsMappedAt(string pattern) => context.McpPattern = pattern;

    [Given(@"^the MCP server is configured with default permissions$")]
    public void GivenDefaultPermissions()
    {
        // No cronlyn.Security: the refusal must come from the default configuration, so the agent even carries the write claim.
        context.McpDefaultPermissions = true;
        context.AgentPermissions.Add("jobs:write");
    }

    [Given(@"^the security exposes job types (.+) only$")]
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
            McpToolNames.ListJobs or McpToolNames.ListJobTypes or McpToolNames.ListQueues or McpToolNames.ListNodes or McpToolNames.GetHealth => [],
            McpToolNames.PauseJob => new() { ["name"] = "nightly-report" },
            McpToolNames.ScheduleJob => new() { ["jobName"] = "send-reminder" },
            _ => new() { ["jobId"] = Guid.NewGuid().ToString("N") },
        };
        context.LastResult = await context.CallMcpToolAsync(tool, arguments);
    }

    [When(@"^the agent calls ""([^""]+)"" with the arguments (\{.*\})$")]
    public async Task WhenTheAgentCallsWithTheArguments(string tool, string json)
    {
        var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(a => a.Key, a => (object?)a.Value);
        context.LastResult = await context.CallMcpToolAsync(tool, arguments);
    }

    [When(@"^the agent calls ""([^""]+)"" for an id that no job has$")]
    public async Task WhenTheAgentCallsForAnUnknownId(string tool)
        => context.LastResult = await context.CallMcpToolAsync(tool, new Dictionary<string, object?> { ["jobId"] = Guid.CreateVersion7().ToString("N") });

    [Then(@"^the call is refused with code ""([^""]+)"" naming ""([^""]+)""$")]
    public void ThenTheCallIsRefusedWithCodeNaming(string code, string name)
    {
        ThenTheCallIsRefusedWithCode(code);
        Error(context.ResultAs<CallToolResult>())["message"]!.GetValue<string>().ShouldContain($"'{name}'", Case.Sensitive);
    }

    [When(@"^the agent calls ""([^""]+)"" for ""([^""]+)""$")]
    public async Task WhenTheAgentCallsFor(string tool, string jobName)
    {
        Dictionary<string, object?> arguments;
        switch (tool)
        {
            case McpToolNames.RetryJobs:
                bulk.Filter = null;
                arguments = new() { ["jobName"] = jobName };
                break;
            case McpToolNames.CancelJobs:
                arguments = new() { ["jobName"] = jobName };
                break;
            case McpToolNames.TriggerJob:
                await context.EnsureStartedAsync(); // the nodes seed the recurring job
                arguments = new() { ["name"] = jobName };
                break;
            case McpToolNames.DiagnoseJob:
                arguments = new() { ["jobName"] = jobName };
                break;
            case McpToolNames.ListRecurringJobs:
                await context.EnsureStartedAsync(); // the Givens that change recurring jobs once the nodes run
                arguments = new() { ["jobName"] = jobName };
                break;
            case McpToolNames.RemoveRecurringJob:
                await context.EnsureStartedAsync(); // the nodes seed declared recurring jobs
                arguments = new() { ["name"] = jobName };
                break;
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

    [When(@"^the agent calls ""([^""]+)"" for the queue ""([^""]+)""$")]
    public async Task WhenTheAgentCallsForTheQueue(string tool, string queue)
        => context.LastResult = await context.CallMcpToolAsync(tool, new Dictionary<string, object?> { ["queue"] = queue });

    [Given(@"^the security allows (\d+) changes per minute per caller$")]
    public void GivenMaxChangesPerMinute(int limit) => context.McpConfiguration.Add(mcp => mcp.MaxChangesPerMinute = limit);

    [When(@"^the agent calls ""([^""]+)"" for the queue ""([^""]+)"" (\d+) times$")]
    public async Task WhenTheAgentCallsForTheQueueTimes(string tool, string queue, int times)
    {
        for (var i = 0; i < times; i++)
        {
            context.LastResult = await context.CallMcpToolAsync(tool, new Dictionary<string, object?> { ["queue"] = queue });
        }
    }

    [Then(@"^the last call is refused with code ""([^""]+)"" and the queue ""([^""]+)"" was changed (\d+) times$")]
    public async Task ThenTheLastCallIsRefusedAndTheQueueWasChanged(string code, string queue, int changes)
    {
        Error(context.ResultAs<CallToolResult>())["code"]!.GetValue<string>().ShouldBe(code);
        var audit = await Storage.QueryAuditAsync(new AuditQuery { Target = queue, Action = "pause-queue" });
        audit.Items.Count.ShouldBe(changes);
    }

    [Then(@"^the refusal is recorded in the audit log with the agent's identity$")]
    public async Task ThenTheRefusalIsRecorded()
    {
        var audit = await Storage.QueryAuditAsync(new AuditQuery { Source = "mcp", Action = context.LastMcpTool });
        var refusal = audit.Items.Where(e => !e.Succeeded).ShouldHaveSingleItem();
        (refusal.Actor, refusal.Result!.Contains(CronlynErrorCodes.RateLimited, StringComparison.Ordinal)).ShouldBe((CronlynTestContext.McpAgentName, true));
    }

    [Then(@"^the call succeeds$")]
    public void ThenTheCallSucceeds()
    {
        var result = context.ResultAs<CallToolResult>();
        result.IsError.ShouldNotBe(true, Text(result));
    }

    [When(@"^the agent calls ""schedule_job"" for ""([^""]+)"" with the cron ""([^""]+)"" and dryRun=(true|false)$")]
    public async Task WhenTheAgentSchedulesWithCron(string jobName, string cron, bool dryRun)
    {
        RegisterBeforeTheHostStarts(jobName);
        context.LastResult = await context.CallMcpToolAsync(
            McpToolNames.ScheduleJob, new Dictionary<string, object?> { ["jobName"] = jobName, ["schedule"] = new Dictionary<string, object?> { ["cron"] = cron }, ["dryRun"] = dryRun });
    }

    [Then(@"^the tools include (.+)$")]
    public void ThenTheToolsInclude(string names)
    {
        var tools = context.ResultAs<IList<McpClientTool>>().Select(t => t.Name).ToHashSet();
        foreach (var name in Quoted(names))
        {
            tools.ShouldContain(name);
        }
    }

    [Then(@"^each tool has a JSON schema for its input and its output$")]
    public void ThenEachToolHasAJsonSchemaForItsInputAndItsOutput()
    {
        foreach (var tool in context.ResultAs<IList<McpClientTool>>())
        {
            tool.ProtocolTool.InputSchema.GetProperty("type").GetString().ShouldBe("object");
            var output = tool.ProtocolTool.OutputSchema.ShouldNotBeNull($"{tool.Name} has no output schema.");
            output.ValueKind.ShouldBe(JsonValueKind.Object, $"{tool.Name} has no output schema.");
            output.GetProperty("type").GetString().ShouldBe("object", $"{tool.Name} has no output schema.");
        }
    }

    [Then(@"^the call is refused with code ""([^""]+)""$")]
    public void ThenTheCallIsRefusedWithCode(string code)
    {
        // Shared with CORE (RecurringJobs, ScheduleKinds, Calendars): a core call stores the CronlynException it threw in LastResult.
        if (context.LastResult is CronlynException exception)
        {
            exception.Code.ShouldBe(code);
            return;
        }

        var result = context.ResultAs<CallToolResult>();
        result.IsError.ShouldBe(true, $"The call was not refused: {Text(result)}");
        (Error(result)["code"]?.GetValue<string>()).ShouldBe(code);
    }

    [Then(@"^the error names the permission ""([^""]+)""$")]
    public void ThenTheErrorNamesThePermission(string permission)
        => Error(context.ResultAs<CallToolResult>())["message"]!.GetValue<string>().ShouldContain(permission, Case.Sensitive);

    [Then(@"^the request is refused with HTTP (\d+)$")]
    public void ThenTheRequestIsRefusedWithHttp(int status)
        => context.ResultAs<HttpResponseMessage>().StatusCode.ShouldBe((HttpStatusCode)status);

    [Then(@"^nothing is scheduled$")]
    public async Task ThenNothingIsScheduled()
    {
        // A refused call schedules nothing either: the steps around this one say whether the call succeeded.
        var name = LastArguments["jobName"]!.GetValue<string>();
        var storage = context.IsStarted ? context.JobStorage : context.SharedInMemoryStorage;
        (await storage.GetRecurringJobAsync(name)).ShouldBeNull();
        (await storage.QueryJobsAsync(new JobQuery { JobName = name, Limit = 1 })).Items.ShouldBeEmpty();
    }

    [Then(@"^the response lists the next (\d+) occurrences and the validation result$")]
    public void ThenTheResponseListsTheNextOccurrences(int count)
    {
        var response = Structured(context.ResultAs<CallToolResult>());
        response["dryRun"]!.GetValue<bool>().ShouldBeTrue();
        response["valid"]!.GetValue<bool>().ShouldBeTrue(response.ToJsonString());
        response["errors"]!.AsArray().ShouldBeEmpty();

        // "0 9 * * 1-5" from Friday 2026-12-04 10:00 UTC: the next five weekdays at 09:00.
        context.Clock.GetUtcNow().ShouldBe(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero));
        var occurrences = response["nextOccurrences"]!.AsArray().Select(o => o!.GetValue<DateTimeOffset>()).ToList();
        DateTimeOffset[] expected = [.. Enumerable.Range(7, 5).Select(day => new DateTimeOffset(2026, 12, day, 9, 0, 0, TimeSpan.Zero))];
        expected.Length.ShouldBe(count);
        occurrences.ShouldBe(expected);
    }

    [Then(@"^the audit log records the authenticated caller's identity, the tool, the arguments and the result$")]
    public async Task ThenTheAuditLogRecordsTheCall()
    {
        var result = context.ResultAs<CallToolResult>();
        result.IsError.ShouldNotBe(true, Text(result));
        var tool = context.LastMcpTool!;
        var key = TargetArguments.First(LastArguments.ContainsKey);
        var target = LastArguments[key]!.GetValue<string>();

        var audit = await Storage.QueryAuditAsync(new AuditQuery { Target = target, Source = "mcp", Action = tool });
        var entry = audit.Items.ShouldHaveSingleItem();
        entry.Actor.ShouldBe(CronlynTestContext.McpAgentName);
        JsonNode.Parse(entry.Arguments!)![key]!.GetValue<string>().ShouldBe(target);
        entry.Succeeded.ShouldBeTrue();
        entry.Result.ShouldNotBeNullOrEmpty();
    }

    [Then(@"^""([^""]+)"" is scheduled with the cron ""([^""]+)""$")]
    public async Task ThenIsScheduledWithTheCron(string name, string cron)
    {
        var result = context.ResultAs<CallToolResult>();
        result.IsError.ShouldNotBe(true, Text(result));
        Structured(result)["dryRun"]!.GetValue<bool>().ShouldBeFalse();
        (await Storage.GetRecurringJobAsync(name)).ShouldNotBeNull().Schedule.Cron.ShouldBe(cron);
    }

    [Then(@"^the job no longer exists$")]
    public async Task ThenTheJobNoLongerExists()
    {
        var result = context.ResultAs<CallToolResult>();
        result.IsError.ShouldNotBe(true, Text(result));
        (await Storage.GetJobAsync(context.LastJobId!.Value)).ShouldBeNull();
    }

    [When(@"^the agent calls ""retry_jobs"" for ""([^""]+)"" created between (\d\d:\d\d) and (\d\d:\d\d) with dryRun=(true|false)$")]
    public async Task WhenTheAgentRetriesJobsCreatedBetween(string jobName, string from, string to, bool dryRun)
    {
        var filter = (jobName, Shared.BulkRetryState.Today(context, from), Shared.BulkRetryState.Today(context, to));
        bulk.Filter = filter;
        context.LastResult = await context.CallMcpToolAsync(McpToolNames.RetryJobs, new Dictionary<string, object?>
        {
            ["jobName"] = jobName,
            ["createdAtOrAfter"] = filter.Item2,
            ["createdBefore"] = filter.Item3,
            ["dryRun"] = dryRun,
        });
    }

    [Then(@"^nothing is retried and the response lists the (\d+) jobs that would be$")]
    public async Task ThenNothingIsRetried(int count)
    {
        var response = Structured(context.ResultAs<CallToolResult>());
        response["dryRun"]!.GetValue<bool>().ShouldBeTrue();
        response["jobIds"]!.AsArray().Select(i => i!.GetValue<string>()).ShouldBe(bulk.Matching.Select(id => id.ToString()));
        bulk.Matching.Count.ShouldBe(count);
        response["nextCursor"].ShouldBeNull();
        foreach (var job in bulk.Jobs)
        {
            (await Storage.GetJobAsync(job.Id)).ShouldNotBeNull().RetryBudgetStart.ShouldBe(0);
        }
    }

    [Then(@"^(\d+) jobs are replayed and the response has a cursor for the next page$")]
    public Task ThenJobsAreReplayedWithACursor(int count) => AssertPageReplayedAsync(count, hasNext: true);

    [Then(@"^the other (\d+) jobs are replayed and the response has no next cursor$")]
    public Task ThenTheOtherJobsAreReplayed(int count) => AssertPageReplayedAsync(count, hasNext: false);

    [When(@"^the agent calls ""retry_jobs"" with that cursor$")]
    public async Task WhenTheAgentCallsRetryJobsWithThatCursor()
    {
        var arguments = new Dictionary<string, object?>(LastArguments.Select(a => KeyValuePair.Create<string, object?>(a.Key, a.Value?.DeepClone())))
        {
            ["cursor"] = _retryCursor ?? throw new InvalidOperationException("The previous retry_jobs call returned no cursor."),
        };
        context.LastResult = await context.CallMcpToolAsync(McpToolNames.RetryJobs, arguments);
    }

    private string? _retryCursor;
    private readonly HashSet<JobId> _replayed = [];

    /// <summary>The last retry_jobs call replayed <paramref name="count"/> jobs never replayed before, and its cursor is set or null.</summary>
    private async Task AssertPageReplayedAsync(int count, bool hasNext)
    {
        var response = Structured(context.ResultAs<CallToolResult>());
        var ids = response["jobIds"]!.AsArray().Select(i => JobId.Parse(i!.GetValue<string>(), CultureInfo.InvariantCulture)).ToList();
        _retryCursor = response["nextCursor"]?.GetValue<string>();
        (response["dryRun"]!.GetValue<bool>(), ids.Count, _retryCursor is not null).ShouldBe((false, count, hasNext));
        await context.WaitUntilIdleAsync();
        foreach (var id in ids)
        {
            _replayed.Add(id).ShouldBeTrue($"{id} was replayed twice.");
            await Shared.BulkRetrySteps.AssertReplayedAsync(context, id);
        }

        if (!hasNext)
        {
            _replayed.ShouldBe(bulk.Jobs.Select(j => j.Id), ignoreOrder: true);
        }
    }

    /// <summary>The recurring job is seeded through the storage SPI when the nodes already run (they seed only the jobs registered before they start).</summary>
    [Given(@"^the agent paused ""([^""]+)"" through MCP$")]
    public async Task GivenTheAgentPausedThroughMcp(string name)
    {
        if (!context.IsStarted)
        {
            context.RegisterJob(name, job => job.RunOn("0 1 * * *"));
            await context.EnsureStartedAsync();
        }
        else
        {
            await context.JobStorage.StoreRecurringJobAsync(name, "0 1 * * *", context.Clock.GetUtcNow());
        }

        context.AgentPermissions.Add("jobs:write");
        var result = await context.CallMcpToolAsync(McpToolNames.PauseJob, new Dictionary<string, object?> { ["name"] = name });
        result.IsError.ShouldNotBe(true, Text(result));
        context.Clock.Advance(TimeSpan.FromSeconds(1));
    }

    private IJobStorage Storage => context.IsStarted ? context.JobStorage : context.SharedInMemoryStorage;

    [Then(@"^at most (\d+) items are returned with a cursor for the next page$")]
    public void ThenAtMostItemsAreReturnedWithACursor(int max)
    {
        var page = Structured(context.ResultAs<CallToolResult>());
        page["items"]!.AsArray().Count.ShouldBeInRange(1, max);
        (page["nextCursor"]?.GetValue<string>()).ShouldNotBeNullOrEmpty("No cursor for the next page.");
    }

    [Then(@"^each item contains only the job id, name, state and the time of its state$")]
    public void ThenEachItemContainsOnlyTheJobIdNameStateAndNextRunTime()
    {
        // Every seeded job is scheduled, so the time of its state is its next run time.
        string[] expected = ["id", "name", "state", "nextRunAt"];
        foreach (var item in Structured(context.ResultAs<CallToolResult>())["items"]!.AsArray())
        {
            var job = item!.AsObject();
            job.Select(p => p.Key).Order(StringComparer.Ordinal).ShouldBe(expected.Order(StringComparer.Ordinal));
            job["state"]!.GetValue<string>().ShouldBe(JobState.Scheduled.ToString());
            job["name"]!.GetValue<string>().ShouldStartWith("bulk-job-", Case.Sensitive);
            job["nextRunAt"]!.GetValue<DateTimeOffset>().ShouldBeGreaterThan(context.Clock.GetUtcNow());
        }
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
        result.IsError.ShouldNotBe(true, Text(result));
        return JsonNode.Parse(result.StructuredContent?.GetRawText() ?? Text(result))!.AsObject();
    }

    private static JsonObject Error(CallToolResult result)
    {
        result.IsError.ShouldBe(true);
        try
        {
            return JsonNode.Parse(result.StructuredContent?.GetRawText() ?? Text(result))!.AsObject();
        }
        catch (JsonException exception)
        {
            throw new Xunit.Sdk.XunitException($"The error carries no code: {Text(result)}", exception);
        }
    }

    private JsonObject LastArguments => context.LastMcpArguments ?? throw new InvalidOperationException("No MCP call in this scenario.");

    [GeneratedRegex(@"""([^""]+)""")]
    private static partial Regex QuotedPattern();

    [When(@"^the agent calls ""backfill_job"" for ""([^""]+)"" from (\S+) to (\S+) with dryRun=(true|false)$")]
    public async Task WhenTheAgentBackfills(string name, string first, string last, bool dryRun)
    {
        await context.EnsureStartedAsync(); // the nodes seed the recurring job
        context.LastResult = await context.CallMcpToolAsync(
            McpToolNames.BackfillJob, new Dictionary<string, object?> { ["name"] = name, ["from"] = first, ["to"] = last, ["dryRun"] = dryRun });
        await context.WaitUntilIdleAsync();
    }

    [Then(@"^the response lists (\d+) occurrences and (\d+) created$")]
    public void ThenTheResponseListsOccurrences(int occurrences, int created)
    {
        var result = Structured(context.ResultAs<CallToolResult>());
        (result["occurrences"]!.AsArray().Count, (int)result["created"]!).ShouldBe((occurrences, created));
    }

    [Then(@"^the audit log records the backfill of ""([^""]+)"" by the agent$")]
    public async Task ThenTheAuditLogRecordsTheBackfill(string name)
    {
        var entry = (await Storage.QueryAuditAsync(new AuditQuery { Target = name, Action = "backfill" })).Items.ShouldHaveSingleItem();
        (entry.Actor, entry.Source, entry.Succeeded).ShouldBe((CronlynTestContext.McpAgentName, "mcp", true));
    }

    [Then(@"^the response lists the finding ""([^""]+)""$")]
    public void ThenTheResponseListsTheFinding(string check)
    {
        var findings = Structured(context.ResultAs<CallToolResult>())["findings"]!.AsArray();
        findings.Select(f => (string)f!["check"]!).ShouldBe([check]);
    }
}
