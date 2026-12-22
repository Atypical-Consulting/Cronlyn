using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Cronlyn.Specs.Steps.Docs;
using ModelContextProtocol.Client;
using static Cronlyn.E2E.TestHelpers;

namespace Cronlyn.E2E;

/// <summary>
/// Smoke test of <c>samples/Cronlyn.Demo</c>: starts it as a user does (<c>dotnet run</c>, SQLite, scripted model, no key, no Docker), waits
/// until the dashboard and the health check answer, and checks that the startup round of the demos produced the states they describe.
/// The background activity is off (<c>Demo:ActivityPerMinute = 0</c>) so the states come from round 0 only.
/// </summary>
[Trait("Category", "slow")]
public sealed class DemoTests(DemoApp demo) : IClassFixture<DemoApp>
{
    [Fact]
    public async Task The_demos_produce_the_states_they_describe()
    {
        (await demo.Http.GetStringAsync("/health", Cancellation)).ShouldBe("Healthy");

        await EventuallyAsync(async () =>
        {
            var status = await demo.Http.GetFromJsonAsync<JsonElement>("/demo/status", Cancellation);
            return Has(status, "charge-legacy-gateway", "DeadLettered")
                && Has(status, "rebuild-search-index", "Succeeded")
                && Has(status, "release-stock", "Succeeded")
                && Has(status, "merge-results", "Succeeded")
                && Has(status, "send-otp", "Expired")
                && Has(status, "tenant-report", "Skipped")
                && Has(status, "summarize-ticket", "Succeeded")
                && Has(status, "summarize-thread", "DeadLettered", "CRN-LLM-BUDGET-EXCEEDED")
                && Has(status, "extract-invoice-fields", "DeadLettered", "CRN-LLM-INVALID-OUTPUT")
                && Has(status, "translate-release-notes", "Succeeded")
                && status.GetProperty("pendingApprovals").EnumerateArray().Any(a => a.GetProperty("source").GetString() == "workflow");
        }, "the startup round's expected states (see /demo/status)", TimeSpan.FromSeconds(90));

        var home = await demo.Http.GetStringAsync("/", Cancellation);
        home.ShouldContain("Sign in as the demo approver");
        home.ShouldContain("0 9 * * 1-5 (Europe/Brussels)");
        home.ShouldContain("CRN-SCHED-AMBIGUOUS");
        home.ShouldContain("Enqueue a failing job");
        (await demo.Http.GetStringAsync("/demo/tokens.css", Cancellation)).ShouldContain("--cr-color-primary");

        // The home page's "Enqueue a failing job" button lands on the new job's execution page in the dashboard.
        using var failure = await demo.Http.PostAsync("/demo/try/failure", new FormUrlEncodedContent([]), Cancellation);
        failure.RequestMessage!.RequestUri!.AbsolutePath.ShouldStartWith("/cronlyn/executions/");
        failure.StatusCode.ShouldBe(HttpStatusCode.OK); // a local visitor opens the dashboard without signing in (demo-operator)

        // A local visitor sees the workflow's approval request but cannot decide; the demo approver can.
        var status = await demo.Http.GetFromJsonAsync<JsonElement>("/demo/status", Cancellation);
        var link = status.GetProperty("pendingApprovals").EnumerateArray().First(a => a.GetProperty("source").GetString() == "workflow").GetProperty("link").GetString()!;
        (await demo.Http.GetStringAsync(link, Cancellation)).ShouldContain("Only a user with the permission");
        using var approver = new HttpClient { BaseAddress = new Uri(demo.Url) };
        using var signIn = await approver.PostAsync("/demo/sign-in", new FormUrlEncodedContent([new("returnUrl", link)]), Cancellation);
        signIn.StatusCode.ShouldBe(HttpStatusCode.OK);
        var page = await signIn.Content.ReadAsStringAsync(Cancellation);
        page.ShouldNotContain("Only a user with the permission");
        page.ShouldContain(">Approve<");
    }

    [Fact]
    public async Task The_MCP_server_refuses_anonymous_callers_and_accepts_the_demo_token()
    {
        using var anonymous = await demo.Http.PostAsync("/cronlyn/mcp", JsonContent.Create(new { }), Cancellation);
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        await using var client = await McpClient.CreateAsync(
            new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(demo.Url + "/cronlyn/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer cronlyn-demo-token" },
            }),
            new McpClientOptions { DiscoverProbeTimeout = Timeout.InfiniteTimeSpan }, // a cold app can answer its first request after the 5 s probe
            cancellationToken: Cancellation);
        var tools = await client.ListToolsAsync(cancellationToken: Cancellation);
        tools.Select(t => t.Name).ShouldContain("explain_failure");

        var result = await client.CallAsync("schedule_job", new() { ["jobName"] = "send-reminder", ["payload"] = new { email = "agent@example.com", topic = "MCP" }, ["dryRun"] = true });
        result.IsError.ShouldNotBe(true, result.Text());
    }

    private static bool Has(JsonElement status, string job, string state, string? errorCode = null)
        => status.GetProperty("demos").EnumerateArray()
            .SelectMany(d => d.GetProperty("jobs").EnumerateArray())
            .Where(j => j.GetProperty("name").GetString() == job)
            .SelectMany(j => j.GetProperty("latest").EnumerateArray())
            .Any(e => e.GetProperty("state").GetString() == state
                && (errorCode is null || (e.TryGetProperty("errorCode", out var code) && code.GetString() == errorCode)));

}

/// <summary>The running demo, shared by the tests of <see cref="DemoTests"/>.</summary>
public sealed class DemoApp : IAsyncLifetime
{
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    private readonly StringBuilder _output = new();
    private readonly string _directory = Dotnet.NewTempDirectory("cronlyn-demo");
    private Process? _demo;

    public string Url { get; } = $"http://127.0.0.1:{Dotnet.FreePort()}";

    public HttpClient Http { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var project = Path.Combine(Dotnet.RepositoryRoot, "samples", "Cronlyn.Demo");
        _demo = Dotnet.Start(project, ["run", "--no-build", "--no-launch-profile", "-c", Configuration, "--", "--urls", Url], _output, new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
            ["ConnectionStrings__sqlite"] = $"Data Source={Path.Combine(_directory, "demo.db")}",
            ["Demo__ActivityPerMinute"] = "0",
            ["Telemetry__ConsoleMetrics"] = "false",
        });
        Http = new HttpClient { BaseAddress = new Uri(Url), Timeout = TimeSpan.FromSeconds(10) };

        await EventuallyAsync(async () => await StatusAsync("/cronlyn") == HttpStatusCode.OK && await StatusAsync("/health") == HttpStatusCode.OK,
            "the demo's dashboard and health check to answer 200", TimeSpan.FromMinutes(2));
    }

    private async Task<HttpStatusCode?> StatusAsync(string path)
    {
        if (_demo!.HasExited)
        {
            throw new InvalidOperationException($"The demo exited with code {_demo.ExitCode}.\n{Dotnet.Text(_output)}");
        }

        try
        {
            using var response = await Http.GetAsync(path, Cancellation);
            return response.StatusCode;
        }
        catch (HttpRequestException)
        {
            return null; // Not listening yet.
        }
        catch (TaskCanceledException e) when (e.InnerException is TimeoutException)
        {
            return null; // Listening, but its first response takes longer than the client's timeout on a loaded machine.
        }
    }

    public async ValueTask DisposeAsync()
    {
        Http?.Dispose();
        if (_demo is { HasExited: false })
        {
            _demo.Kill(entireProcessTree: true);
            await _demo.WaitForExitAsync();
        }

        _demo?.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: the OS cleans the temp folder.
        }
    }
}
