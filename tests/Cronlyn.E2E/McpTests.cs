using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using static Cronlyn.E2E.TestHelpers;

namespace Cronlyn.E2E;

/// <summary>The MCP server of the generated app, reached from this (separate) process with the official MCP C# client and real credentials.</summary>
[Collection(WorkerAppCollection.Name)]
[Trait("Category", "slow")]
public sealed class McpTests(WorkerApp app)
{
    // In ordinal order, as the assertions sort the names the server lists.
    private static readonly string[] Tools =
    [
        "backfill_job", "cancel_job", "cancel_jobs", "delete_job", "diagnose_job", "explain_failure", "get_execution_logs", "get_health", "get_job",
        "list_approvals", "list_job_types", "list_jobs", "list_nodes", "list_queues", "list_recurring_jobs", "pause_job", "pause_queue",
        "remove_recurring_job", "retry_job", "retry_jobs",
        "schedule_job", "trigger_job", "update_job",
    ];

    [Fact]
    public async Task Lists_the_tools_with_their_input_and_output_schemas()
    {
        await using var client = await app.McpAsync("rita");

        var tools = await client.ListToolsAsync(cancellationToken: Cancellation);

        tools.Select(t => t.Name).Order(StringComparer.Ordinal).ShouldBe(Tools);
        foreach (var tool in tools)
        {
            tool.Description.ShouldNotBeNullOrWhiteSpace(tool.Name);
            tool.JsonSchema.GetProperty("type").GetString().ShouldBe("object", tool.Name);
            tool.ProtocolTool.OutputSchema.ShouldNotBeNull($"{tool.Name} has no output schema");
            tool.ProtocolTool.OutputSchema.Value.GetProperty("type").GetString().ShouldBe("object", tool.Name);
        }

        var schedule = tools.Single(t => t.Name == "schedule_job").JsonSchema;
        schedule.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldBe(["jobName"]);
        foreach (var property in new[] { "jobName", "payload", "schedule", "recurringJobName", "runAt", "delaySeconds", "dryRun" })
        {
            schedule.GetProperty("properties").TryGetProperty(property, out _).ShouldBeTrue(property);
        }

        tools.Single(t => t.Name == "delete_job").ProtocolTool.Annotations?.DestructiveHint.ShouldBe(true);
        tools.Single(t => t.Name == "list_jobs").ProtocolTool.Annotations?.ReadOnlyHint.ShouldBe(true);
    }

    [Fact]
    public async Task A_read_tool_answers_with_structured_content_and_redacted_logs()
    {
        var id = await app.DeadLetteredJobAsync();
        await using var client = await app.McpAsync("rita");

        var list = await client.CallAsync("list_jobs", new() { ["jobName"] = "always-fails", ["state"] = "DeadLettered" });
        list.IsError.ShouldNotBe(true, list.Text());
        list.Structured().GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ShouldContain(id);

        var job = (await client.CallAsync("get_job", new() { ["jobId"] = id })).Structured();
        job.GetProperty("name").GetString().ShouldBe("always-fails");
        job.GetProperty("attempts")[0].GetProperty("exceptionType").GetString().ShouldBe("System.TimeoutException");

        var logs = await client.CallAsync("get_execution_logs", new() { ["jobId"] = id });
        var lines = logs.Structured().GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("message").GetString()!).ToList();
        lines.ShouldContain(l => l.Contains("[REDACTED]", StringComparison.Ordinal));
        (logs.Text() + logs.Structured().GetRawText()).ShouldNotContain("hunter2");

        var explanation = (await client.CallAsync("explain_failure", new() { ["jobId"] = id })).Structured();
        explanation.GetProperty("summary").GetString().ShouldNotBeNullOrWhiteSpace();
        explanation.GetRawText().ShouldNotContain("hunter2");
    }

    [Fact]
    public async Task A_write_without_the_permission_is_refused()
    {
        await using var client = await app.McpAsync("rita");

        var result = await client.CallAsync("schedule_job", new() { ["jobName"] = "heartbeat", ["dryRun"] = true });

        result.IsError.ShouldBe(true);
        result.Structured().GetProperty("code").GetString().ShouldBe("CRN-FORBIDDEN");
        result.Structured().GetProperty("message").GetString()!.ShouldContain("jobs:write");
        (await app.AuditAsync()).ShouldContain(e => e.Actor == "rita" && e.Source == "mcp" && e.Action == "schedule_job");
    }

    [Fact]
    public async Task A_permitted_write_with_dry_run_changes_nothing()
    {
        await using var client = await app.McpAsync("otto");
        var before = await CountAsync(client, "slow-progress");

        var result = await client.CallAsync("schedule_job", new() { ["jobName"] = "slow-progress", ["schedule"] = new Dictionary<string, object?> { ["cron"] = "*/5 * * * *" }, ["dryRun"] = true });

        result.IsError.ShouldNotBe(true, result.Text());
        var structured = result.Structured();
        structured.GetProperty("dryRun").GetBoolean().ShouldBeTrue();
        structured.GetProperty("valid").GetBoolean().ShouldBeTrue();
        structured.GetProperty("nextOccurrences").GetArrayLength().ShouldBe(5);
        structured.GetProperty("jobId").ValueKind.ShouldBe(JsonValueKind.Null);
        (await CountAsync(client, "slow-progress")).ShouldBe(before);

        var pause = await client.CallAsync("pause_job", new() { ["name"] = "slow-progress", ["dryRun"] = true });
        pause.IsError.ShouldNotBe(true, pause.Text());
        pause.Structured().GetProperty("valid").GetBoolean().ShouldBeTrue();

        // The calls are audited with the caller; the schedule itself was never changed.
        var audit = await app.AuditAsync();
        audit.ShouldContain(e => e.Actor == "otto" && e.Source == "mcp" && e.Action == "schedule_job" && e.Target == "slow-progress");
        audit.ShouldContain(e => e.Actor == "otto" && e.Source == "mcp" && e.Action == "pause_job" && e.Target == "slow-progress");
        audit.ShouldNotContain(e => e.Target == "slow-progress" && (e.Action == "schedule-recurring" || e.Action == "pause"));
    }

    [Fact]
    public async Task An_API_key_signs_the_caller_in_and_the_audit_names_the_key()
    {
        await using var client = await app.McpWithApiKeyAsync();

        (await client.CallAsync("list_jobs", new() { ["jobName"] = "heartbeat" })).IsError.ShouldNotBe(true);
        var result = await client.CallAsync("schedule_job", new() { ["jobName"] = "heartbeat", ["dryRun"] = true });
        result.IsError.ShouldNotBe(true, result.Text());

        var audit = await app.AuditAsync();
        audit.ShouldContain(e => e.Actor == "api-key:" + WorkerApp.ApiKeyName && e.Source == "mcp" && e.Action == "schedule_job");
        audit.ShouldNotContain(e => e.Actor.Contains(app.ApiKey, StringComparison.Ordinal));
        app.Output.ShouldNotContain(app.ApiKey);

        // A wrong key gets a 401 that does not say what was wrong.
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, app.McpEndpoint)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Accept", "application/json, text/event-stream");
        request.Headers.Add("X-Api-Key", app.ApiKey + "x");
        using var refused = await http.SendAsync(request, Cancellation);
        refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await refused.Content.ReadAsStringAsync(Cancellation)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_credentials_the_endpoint_answers_401()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.McpEndpoint),
            TransportMode = HttpTransportMode.StreamableHttp,
        });
        var refused = await Should.ThrowAsync<Exception>(async () => await McpClient.CreateAsync(transport, cancellationToken: Cancellation));
        refused.ToString().ShouldContain("401");

        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, app.McpEndpoint)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Accept", "application/json, text/event-stream");
        request.Headers.Add("Authorization", "Bearer not-a-token");
        (await http.SendAsync(request, Cancellation)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_GET_on_the_endpoint_answers_405_not_the_dashboard()
    {
        // The server is stateless: no server-initiated stream. Clients (the MCP Inspector) open one with GET and expect 405.
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, app.McpEndpoint);
        request.Headers.Add("Accept", "text/event-stream");
        request.Headers.Add("Authorization", "Bearer " + await app.TokenAsync("rita"));

        using var response = await http.SendAsync(request, Cancellation);

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    private static readonly string[] NpxPaths = ["/opt/homebrew/bin/npx", "/usr/local/bin/npx", "/usr/bin/npx"];

    [Fact]
    public async Task The_MCP_Inspector_CLI_lists_the_tools()
    {
        var npx = NpxPaths.FirstOrDefault(File.Exists) ?? throw SkipException.ForSkip("npx is not installed.");

        var info = new ProcessStartInfo(npx)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        foreach (var argument in new[]
        {
            "-y", "@modelcontextprotocol/inspector", "--cli", app.McpEndpoint, "--transport", "http",
            "--method", "tools/list", "--header", "Authorization: Bearer " + await app.TokenAsync("rita"),
        })
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync(Cancellation);
        var stderr = process.StandardError.ReadToEndAsync(Cancellation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw SkipException.ForSkip("The MCP Inspector CLI did not finish within 3 minutes (no network to download it?).");
        }

        var output = await stdout;
        var errors = await stderr;
        if (output.Length == 0 && errors.Contains("npm", StringComparison.OrdinalIgnoreCase))
        {
            throw SkipException.ForSkip($"npx could not run the MCP Inspector: {errors}");
        }
        process.ExitCode.ShouldBe(0, $"{output}\n{errors}");
        JsonElement.Parse(output).GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Order(StringComparer.Ordinal).ShouldBe(Tools);
    }

    private static async Task<int> CountAsync(McpClient client, string jobName)
    {
        var result = await client.CallAsync("list_jobs", new() { ["jobName"] = jobName });
        return result.Structured().GetProperty("items").GetArrayLength();
    }
}
