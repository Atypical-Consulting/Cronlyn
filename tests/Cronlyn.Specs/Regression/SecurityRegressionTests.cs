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

/// <summary>Regressions found by the security review; each test fails on the code before its fix.</summary>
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

    // ------------------------------------------------------------------ API keys only on the MCP endpoint

    [Fact]
    public async Task When_API_keys_are_the_only_scheme_the_dashboard_and_app_endpoints_refuse_a_key()
    {
        var key = CronlynApiKeys.NewKey();
        await using var app = await WebAppAsync(ApiKeys(("ci", key, "jobs:read, jobs:write")), security: null);
        var http = app.GetTestClient();
        http.DefaultRequestHeaders.Add(CronlynApiKeys.Header, key);

        (await http.GetAsync("/cronlyn", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await http.GetAsync("/app", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        await using var mcp = await McpClientAsync(app, key);
        (await mcp.ListToolsAsync(cancellationToken: Ct)).ShouldContain(t => t.Name == McpToolNames.ListJobs);
    }

    // ------------------------------------------------------------------ the dashboard's local-only shortcut

    [Theory]
    [InlineData(null, null, HttpStatusCode.OK)]
    [InlineData("X-Forwarded-For", "127.0.0.1", HttpStatusCode.Forbidden)]
    [InlineData("X-Original-For", "127.0.0.1:5000", HttpStatusCode.Forbidden)]
    [InlineData("Forwarded", "for=127.0.0.1", HttpStatusCode.Forbidden)]
    [InlineData("Host", "rebind.attacker.example", HttpStatusCode.Forbidden)]
    public async Task Without_security_the_dashboard_refuses_proxied_and_rebound_requests(string? header, string? value, HttpStatusCode expected)
    {
        await using var app = await WebAppAsync(apiKeys: null, security: null, configure: false);

        var context = await app.GetTestServer().SendAsync(c =>
        {
            c.Request.Method = HttpMethods.Get;
            c.Request.Path = "/cronlyn";
            c.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
            if (header is "Host")
            {
                c.Request.Host = new HostString(value!);
            }
            else if (header is not null)
            {
                c.Request.Headers[header] = value;
            }
        }, Ct);

        ((HttpStatusCode)context.Response.StatusCode).ShouldBe(expected);
    }

    // ------------------------------------------------------------------ MCP approvals

    [Fact]
    public async Task An_approval_is_good_for_one_call_by_the_agent_that_requested_it()
    {
        var (agent, other) = (CronlynApiKeys.NewKey(), CronlynApiKeys.NewKey());
        await using var app = await WebAppAsync(
            ApiKeys(("agent", agent, "jobs:read, jobs:write"), ("other", other, "jobs:read, jobs:write")),
            security: s => s.MapRole("approver", CronlynPermissions.ApprovalsDecide),
            mcp: m => m.RequireApproval(McpToolNames.PauseJob));
        await app.Services.GetRequiredService<IJobStorage>().SeedRecurringJobAsync(new RecurringJobSeed { Name = "nightly-report", Cron = "0 3 * * *", Now = Now }, Ct);

        await using var agentClient = await McpClientAsync(app, agent);
        await using var otherClient = await McpClientAsync(app, other);
        var requested = await agentClient.CallToolAsync(McpToolNames.PauseJob, new Dictionary<string, object?> { ["name"] = "nightly-report" }, cancellationToken: Ct);
        var approvalId = requested.StructuredContent!.Value.GetProperty("approvalRequestId").GetInt64();
        using (var scope = app.Services.CreateScope())
        {
            var approver = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "lead"), new Claim(ClaimTypes.Role, "approver")], "test"));
            (await scope.ServiceProvider.GetRequiredService<ApprovalService>().ApproveAsync(approvalId, approver, cancellationToken: Ct)).State.ShouldBe(ApprovalState.Approved);
        }

        var redeem = new Dictionary<string, object?> { ["name"] = "nightly-report", ["approvalRequestId"] = approvalId };
        (await otherClient.CallToolAsync(McpToolNames.PauseJob, redeem, cancellationToken: Ct)).IsError.ShouldBe(true);
        (await agentClient.CallToolAsync(McpToolNames.PauseJob, redeem, cancellationToken: Ct)).IsError.ShouldNotBe(true);
        (await agentClient.CallToolAsync(McpToolNames.PauseJob, new Dictionary<string, object?>(redeem) { ["resume"] = true }, cancellationToken: Ct)).IsError.ShouldBe(true);

        (await app.Services.GetRequiredService<IJobStorage>().GetRecurringJobAsync("nightly-report", Ct))!.IsPaused.ShouldBeTrue();
    }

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

    // ------------------------------------------------------------------ Authorize rules on the dashboard's counts and audit page

    [Fact]
    public async Task The_dashboard_hides_jobs_a_rule_refuses_from_the_retry_all_count_and_the_audit_page()
    {
        await using var provider = Services(s => s
            .MapRole("ops", CronlynPermissions.All)
            .Authorize((user, action, job) => job.Queue != "billing" || user.IsInRole("finance")));
        var storage = provider.GetRequiredService<IJobStorage>();
        var billing = await DeadLetterAsync(storage, "charge-card", "billing", "declined");
        var sync = await DeadLetterAsync(storage, "sync-invoices", "default", "timeout");
        foreach (var id in (JobId[])[billing, sync])
        {
            await storage.AppendAuditAsync(new AuditEntry { Timestamp = Now, Actor = "code", Source = "code", Action = "retry", Target = id.ToString() }, Ct);
        }

        using var scope = provider.CreateScope();
        await using var bunit = new BunitContext();
        bunit.JSInterop.Mode = JSRuntimeMode.Loose;
        foreach (var type in (Type[])[typeof(IJobStorage), typeof(IJobScheduler), typeof(CronlynActor), typeof(IFailureExplainer), typeof(SecretRedactor), typeof(CronlynAuthorization), typeof(JobRegistry), typeof(TimeProvider)])
        {
            bunit.Services.AddSingleton(type, scope.ServiceProvider.GetRequiredService(type));
        }

        bunit.Services.AddCronlynDashboardComponents();
        bunit.AddAuthorization().SetAuthorized("auditor").SetRoles("ops");

        bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("http://localhost/?state=DeadLettered");
        var home = bunit.Render<Home>();
        home.Markup.ShouldContain("1 dead-lettered job matches the filter.");

        var audit = bunit.Render<AuditPage>();
        audit.Markup.ShouldContain(sync.ToString());
        audit.Markup.ShouldNotContain(billing.ToString());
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
    private static async Task<JobId> DeadLetterAsync(IJobStorage storage, string name, string queue, string error)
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

    private static IConfiguration ApiKeys(params (string Name, string Key, string Permissions)[] keys)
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
    private static async Task<WebApplication> WebAppAsync(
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

    private static async Task<McpClient> McpClientAsync(WebApplication app, string key)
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
