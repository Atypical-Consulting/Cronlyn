using System.Net;
using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Components.Pages;
using Cronlyn.Mcp;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace Cronlyn.Specs.Regression;

/// <summary>
/// Regressions found by the security review; each test fails on the code before its fix. The fixes a scenario describes moved to
/// Security.feature, MCPServer.feature and Dashboard.feature; their steps reuse the helpers below.
/// </summary>
public sealed class SecurityRegressionTests
{
    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------ secret redaction

    [Theory]
    [InlineData("""{"password":"hunter2","user":"app"}""", "hunter2")]
    [InlineData("aws_secret_access_key = wJalrXUtnFEMIK7MDENG", "wJalrXUtnFEMIK7MDENG")]
    [InlineData("connecting to postgres://app:s3cr3t@db:5432/orders failed", "s3cr3t")]
    [InlineData("rejected eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U", "eyJzdWIiOiIxMjM0NTY3ODkwIn0")]
    [InlineData("key crn_abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG leaked", "crn_abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG")]
    [InlineData("DefaultEndpointsProtocol=https;AccountName=acme;AccountKey=bXlrZXk9PQ==;EndpointSuffix=core.windows.net", "bXlrZXk9PQ==")]
    [InlineData("Authorization: Basic dXNlcjpwYXNz", "dXNlcjpwYXNz")]
    [InlineData("GET /blob?sv=2022-11-02&sig=abcDEF123%3D&se=2026", "abcDEF123")]
    [InlineData("github token ghp_abcdefghijklmnopqrstuvwxyz0123456789 found", "ghp_abcdefghijklmnopqrstuvwxyz0123456789")]
    public void The_redactor_removes_the_secret(string text, string secret)
    {
        var redacted = new SecretRedactor([]).Redact(text);

        redacted.ShouldNotContain(secret);
        redacted.ShouldContain(SecretRedactor.Replacement);
    }

    [Fact]
    public void The_redactor_leaves_ordinary_text_alone()
        => new SecretRedactor([]).Redact("3 tokens used; the password_hash column is indexed").ShouldBe("3 tokens used; the password_hash column is indexed");

    [Fact]
    public async Task A_failure_explanation_redacts_the_attempts_it_returns()
    {
        await using var provider = Services(security: null);
        var storage = provider.GetRequiredService<IJobStorage>();
        var id = await DeadLetterAsync(storage, "sync-invoices", "default", "Login failed: Password=hunter2");

        var explanation = await provider.GetRequiredService<IFailureExplainer>().ExplainAsync(id, Ct);

        var attempt = explanation.Attempts.ShouldHaveSingleItem();
        attempt.ExceptionMessage.ShouldBe("Login failed: Password=[REDACTED]");
        attempt.ExceptionDetails!.ShouldNotContain("hunter2");
    }

    // ------------------------------------------------------------------ MCP arguments

    [Theory]
    [InlineData("jobId")]
    [InlineData("JobId")]
    [InlineData("JOBID")]
    public async Task An_Authorize_rule_cannot_be_bypassed_by_the_case_of_an_argument_name(string argument)
    {
        var key = CronlynApiKeys.NewKey();
        await using var app = await WebAppAsync(
            ApiKeys(("agent", key, "jobs:read")),
            security: s => s.Authorize((user, action, job) => job.Queue != "billing"));
        var billing = await DeadLetterAsync(app.Services.GetRequiredService<IJobStorage>(), "charge-card", "billing", "declined");

        await using var client = await McpClientAsync(app, key);
        var result = await client.CallToolAsync(McpToolNames.GetJob, new Dictionary<string, object?> { [argument] = billing.ToString() }, cancellationToken: Ct);

        result.IsError.ShouldBe(true);
        result.StructuredContent?.GetRawText().ShouldNotContain("charge-card");
    }

    // ------------------------------------------------------------------ helpers

    private static ServiceProvider Services(Action<CronlynSecurityBuilder>? security)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCronlynClient(cronlyn =>
        {
            cronlyn.UseInMemory();
            if (security is not null)
            {
                cronlyn.Security(security);
            }
        });
        return services.BuildServiceProvider();
    }

    /// <summary>A job of <paramref name="name"/> in <paramref name="queue"/>, dead-lettered after one failed attempt.</summary>
    internal static async Task<JobId> DeadLetterAsync(IJobStorage storage, string name, string queue, string error)
    {
        var id = JobId.New(TimeProvider.System);
        await storage.EnqueueAsync(new NewJob { Id = id, JobName = name, State = JobState.Enqueued, Queue = queue, CreatedAt = Now, DueAt = Now });
        var lease = (await storage.TryAcquireAsync(new AcquireRequest { NodeId = "test", Queues = [queue], JobNames = [name], Now = Now }))!;
        await storage.CompleteAttemptAsync(lease, new AttemptCompletion
        {
            Outcome = AttemptOutcome.Failed,
            NewState = JobState.DeadLettered,
            FinishedAt = Now,
            ExceptionType = "System.InvalidOperationException",
            ExceptionMessage = error,
            ExceptionDetails = $"System.InvalidOperationException: {error}\n   at Job.RunAsync()",
        });
        return id;
    }

    internal static IConfiguration ApiKeys(params (string Name, string Key, string Permissions)[] keys)
        => new ConfigurationBuilder().AddInMemoryCollection(keys.SelectMany(k => new KeyValuePair<string, string?>[]
        {
            new($"{k.Name}:Hash", CronlynApiKeys.Hash(k.Key)),
            new($"{k.Name}:Permissions", k.Permissions),
        })).Build();

    /// <summary>
    /// An app with the dashboard, the MCP endpoint and an endpoint of its own (<c>/app</c>) that requires an authenticated user, whose only
    /// authentication scheme is Cronlyn's API keys (when <paramref name="apiKeys"/> is set). <paramref name="configure"/> false: no
    /// <c>cronlyn.Security</c> at all.
    /// </summary>
    internal static async Task<WebApplication> WebAppAsync(
        IConfiguration? apiKeys, Action<CronlynSecurityBuilder>? security, Action<CronlynMcpOptions>? mcp = null, bool configure = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCronlynClient(cronlyn =>
        {
            cronlyn.UseInMemory();
            cronlyn.AddMcp(mcp);
            if (configure)
            {
                cronlyn.Security(s =>
                {
                    if (apiKeys is not null)
                    {
                        s.AddApiKeys(apiKeys);
                    }

                    security?.Invoke(s);
                });
            }
        });
        builder.Services.AddCronlynDashboard();

        var app = builder.Build();
        app.MapCronlynDashboard();
        app.MapCronlynMcp();
        app.MapGet("/app", () => "the app's own data").RequireAuthorization();
        await app.StartAsync();
        return app;
    }

    internal static async Task<McpClient> McpClientAsync(WebApplication app, string key)
    {
        var http = app.GetTestClient();
        http.DefaultRequestHeaders.Add(CronlynApiKeys.Header, key);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/cronlyn/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            http,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }
}
