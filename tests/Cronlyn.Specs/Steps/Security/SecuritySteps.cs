using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Cronlyn.Api;
using Cronlyn.Dashboard;
using Cronlyn.Mcp;
using Cronlyn.Specs.Steps.Dashboard;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Cronlyn.Specs.Steps.Security;

/// <summary>
/// AUTH work package: Security.feature. The dashboard through its TestServer app (<see cref="DashboardDriver"/>), the MCP endpoint through
/// the MCP host of <see cref="CronlynTestContext"/>, approvals through the first node's <see cref="ApprovalService"/>. Every app gets the
/// scenario's <c>cronlyn.Security</c> from <see cref="CronlynTestContext.ConfigureSecurity"/>.
/// </summary>
[Binding]
public sealed class SecuritySteps(CronlynTestContext context, DashboardDriver dashboard)
{
    private const string BillingRule = "billing";
    private readonly List<(string Name, string Queue)> _deadLettered = [];
    private readonly Dictionary<string, JobId> _jobs = [];
    private ApprovalRequest? _approval;
    private Exception? _refusal;

    // ---------------------------------------------------------------- configuration

    [Given(@"^the security maps the role ""([^""]+)"" to ""([^""]+)""$")]
    public void GivenTheSecurityMapsTheRole(string role, string permissions)
        => context.ConfigureSecurity(s => s.MapRole(role, Permissions(permissions)));

    [Given(@"^the security maps the role ""([^""]+)"" to all permissions$")]
    public void GivenTheSecurityMapsTheRoleToAll(string role)
        => context.ConfigureSecurity(s => s.MapRole(role, CronlynPermissions.All));

    [Given(@"^the security maps the scope ""([^""]+)"" to ""([^""]+)""$")]
    public void GivenTheSecurityMapsTheScope(string scope, string permissions)
        => context.ConfigureSecurity(s => s.MapScope(scope, Permissions(permissions)));

    [Given(@"^the agent's token carries the scope ""([^""]+)""$")]
    public void GivenTheAgentsTokenCarriesTheScope(string scope)
    {
        // Only the scope grants anything: the MCP host maps no permission claim.
        context.McpDefaultPermissions = true;
        context.AgentClaims.Add(new Claim("scp", $"openid {scope}"));
    }

    [Given(@"^an Authorize rule refuses jobs in the queue ""([^""]+)"" to users outside the role ""([^""]+)""$")]
    public void GivenAnAuthorizeRuleRefuses(string queue, string role)
        => context.ConfigureSecurity(s => s.Authorize((user, action, job) => job.Queue != queue || user.IsInRole(role)));

    [Given(@"^no security is configured$")]
    public void GivenNoSecurityIsConfigured()
    {
        context.HasSecurity.ShouldBeFalse();
        context.McpDefaultPermissions = true;
    }

    [Given(@"^the API key ""([^""]+)"" is configured by its SHA-256 hash with ""([^""]+)""$")]
    public void GivenTheApiKeyIsConfigured(string name, string permissions)
    {
        if (context.ApiKeyValues.Count == 0)
        {
            context.McpDefaultPermissions = true;
            context.ConfigureSecurity(s => s.AddApiKeys(context.ApiKeys.Root));
        }

        var key = context.ApiKeyValues[name] = CronlynApiKeys.NewKey();
        context.ApiKeys.Add(name, CronlynApiKeys.Hash(key), permissions);
    }

    [When(@"^""([^""]+)"" is removed from the configuration$")]
    public void WhenTheKeyIsRemovedFromTheConfiguration(string name) => context.ApiKeys.Remove(name);

    [Given(@"^the security adds the OIDC preset ""([^""]+)"" and maps the role ""([^""]+)"" to ""([^""]+)""$")]
    public void GivenTheSecurityAddsTheOidcPreset(string scheme, string role, string permissions)
        => context.ConfigureSecurity(s => s
            .AddOidc(scheme, o =>
            {
                o.ClientId = "cronlyn-dashboard";
                o.Configuration = new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://login.example.com/authorize" };
            })
            .MapRole(role, Permissions(permissions)));

    // ---------------------------------------------------------------- jobs

    [Given(@"^""([^""]+)"" in the queue ""([^""]+)"" is dead-lettered$")]
    public void GivenInTheQueueIsDeadLettered(string name, string queue)
    {
        if (_deadLettered.Count == 0)
        {
            context.CronlynConfiguration.Add(c => c.Queues = ["default", BillingRule]);
        }

        context.RegisterJob(name, job => (job.Queue, job.Retry) = (queue, RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1))));
        context.Runs.Throw(name, () => new InvalidOperationException($"Simulated failure of '{name}'."));
        _deadLettered.Add((name, queue));
    }

    /// <summary>Enqueues the jobs of the Given steps once, and runs them until they are dead-lettered.</summary>
    private async Task<JobId> JobAsync(string name)
    {
        if (_jobs.Count == 0)
        {
            foreach (var (job, _) in _deadLettered)
            {
                _jobs[job] = await context.EnqueueAsync(job);
            }

            await context.RunPendingAsync();
        }

        return _jobs[name];
    }

    [Given(@"^an approval request for ""([^""]+)"" on ""([^""]+)"" in the queue ""([^""]+)"" is pending$")]
    public async Task GivenAnApprovalRequestIsPending(string tool, string jobName, string queue)
    {
        context.RegisterJob(jobName, job => job.Queue = queue);
        _approval = await (await ApprovalsAsync()).RequestAsync(new NewApprovalRequest { Source = "mcp", RequestedBy = "agent", Action = tool, Target = jobName });
    }

    // ---------------------------------------------------------------- dashboard

    [When(@"^a user in the role ""([^""]+)"" retries ""([^""]+)"" from the dashboard$")]
    public async Task WhenAUserInTheRoleRetriesFromTheDashboard(string role, string name)
    {
        var id = _deadLettered.Count > 0 ? await JobAsync(name) : (await context.FindLatestJobAsync(name))!.Id;
        context.LastJobId = id;
        try
        {
            await DashboardAsAsync($"{role}-user@example.com;{role}", actions => actions.RetryAsync(id));
        }
        catch (UnauthorizedAccessException e)
        {
            _refusal = e;
        }
    }

    [Then(@"^the dashboard refuses it$")]
    public void ThenTheDashboardRefusesIt() => _refusal.ShouldBeOfType<UnauthorizedAccessException>();

    [Then(@"^a signed-in user in no mapped role is refused the dashboard with HTTP 403$")]
    public async Task ThenAnUnmappedUserIsRefused()
    {
        (await dashboard.GetAsync("/cronlyn", "nobody@example.com;guest")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await dashboard.GetAsync("/cronlyn", "ops@example.com;ops-admin")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Then(@"^the dashboard answers local requests and refuses remote ones$")]
    public async Task ThenTheDashboardAnswersLocalRequestsOnly()
    {
        (await dashboard.GetAsync("/cronlyn", user: null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var server = (await dashboard.AppAsync()).GetTestServer();
        var remote = await server.SendAsync(request =>
        {
            request.Request.Method = "GET";
            request.Request.Path = "/cronlyn";
            request.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        });
        remote.Response.StatusCode.ShouldBe(StatusCodes.Forbidden);
    }

    [Then(@"^they are redirected to the identity provider's sign-in page$")]
    public void ThenTheyAreRedirectedToTheIdentityProvider()
    {
        dashboard.Response!.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var location = dashboard.Response.Headers.Location!.ToString();
        location.ShouldStartWith("https://login.example.com/authorize?");
        location.ShouldContain("client_id=cronlyn-dashboard");
        location.ShouldContain("response_type=code");
        location.ShouldContain("code_challenge="); // PKCE
    }

    // ---------------------------------------------------------------- MCP

    [When(@"^an agent in the role ""([^""]+)"" calls ""([^""]+)"" for ""([^""]+)""$")]
    public async Task WhenAnAgentInTheRoleCalls(string role, string tool, string name)
    {
        context.AgentClaims.Add(new Claim(ClaimTypes.Role, role));
        context.LastResult = await context.CallMcpToolAsync(tool, new Dictionary<string, object?> { ["jobId"] = (await JobAsync(name)).ToString() });
    }

    [When(@"^an agent in the role ""([^""]+)"" calls ""([^""]+)"" with the arguments (\{.*\})$")]
    public async Task WhenAnAgentInTheRoleCallsWithTheArguments(string role, string tool, string json)
    {
        context.AgentClaims.Add(new Claim(ClaimTypes.Role, role));
        var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(a => a.Key, a => (object?)a.Value);
        context.LastResult = await context.CallMcpToolAsync(tool, arguments);
    }

    [When(@"^a client calls ""([^""]+)"" for ""([^""]+)"" with the key ""([^""]+)"" in the ""X-Api-Key"" header$")]
    public async Task WhenAClientCallsWithTheKeyInTheHeader(string tool, string name, string key)
    {
        var job = await context.FindLatestJobAsync(name) ?? throw new InvalidOperationException($"No job named '{name}'.");
        context.LastJobId = job.Id;
        using var response = await CallAsync(tool, new() { ["jobId"] = job.Id.ToString() }, KeyHeader(key));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).ShouldNotContain("\"isError\":true");
    }

    [When(@"^a client sends an MCP request with the key ""([^""]+)"" as a bearer token$")]
    public async Task WhenAClientSendsAnMcpRequestWithTheKeyAsABearerToken(string key)
        => context.LastResult = await CallAsync(McpToolNames.ListJobs, [], Bearer(key));

    [Then(@"^both keys are accepted, as a bearer token and in the ""X-Api-Key"" header$")]
    public async Task ThenBothKeysAreAccepted()
    {
        foreach (var key in context.ApiKeyValues.Keys)
        {
            await ShouldBeAcceptedAsync(key);
        }
    }

    [Then(@"^the key ""([^""]+)"" is refused with HTTP 401 and the key ""([^""]+)"" is still accepted$")]
    public async Task ThenTheKeyIsRefusedAndTheOtherAccepted(string revoked, string active)
    {
        foreach (var header in new[] { Bearer(revoked), KeyHeader(revoked) })
        {
            using var response = await CallAsync(McpToolNames.ListJobs, [], header);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            response.Headers.WwwAuthenticate.ToString().ShouldNotContain(context.ApiKeyValues[revoked]);
        }

        await ShouldBeAcceptedAsync(active);
    }

    [Then(@"^an authenticated agent can call ""list_jobs"" but ""retry_job"" is refused with code ""([^""]+)""$")]
    public async Task ThenTheAgentIsReadOnly(string code)
    {
        context.AgentPermissions.Add("jobs:write"); // a claim nothing maps by default
        (await context.CallMcpToolAsync(McpToolNames.ListJobs)).IsError.ShouldNotBe(true);
        var retry = await context.CallMcpToolAsync(McpToolNames.RetryJob, new Dictionary<string, object?> { ["jobId"] = JobId.New(context.Clock).ToString() });
        retry.IsError.ShouldBe(true);
        retry.StructuredContent!.Value.GetProperty("code").GetString().ShouldBe(code);
    }

    [Then(@"^the audit log records the actor ""([^""]+)""$")]
    public async Task ThenTheAuditLogRecordsTheActor(string actor)
    {
        var audit = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Source = "mcp", Action = McpToolNames.RetryJob })).Items;
        audit.ShouldHaveSingleItem().Actor.ShouldBe(actor);
        (await context.JobStorage.QueryAuditAsync(new AuditQuery { Action = "retry", Target = context.LastJobId.ToString() })).Items
            .ShouldHaveSingleItem().Actor.ShouldBe(actor);
    }

    [Then(@"^the key appears neither in the logs nor in the audit log$")]
    public async Task ThenTheKeyAppearsNowhere()
    {
        context.McpLogs.Entries.ShouldNotBeEmpty();
        var logs = string.Join('\n', context.McpLogs.Entries.Select(e => $"{e.Message} {string.Join(' ', e.Scope.Values)}"));
        var audit = JsonSerializer.Serialize((await context.JobStorage.QueryAuditAsync(new AuditQuery())).Items);
        foreach (var (name, key) in context.ApiKeyValues)
        {
            logs.ShouldNotContain(key);
            audit.ShouldNotContain(key);
            audit.ShouldNotContain(CronlynApiKeys.Hash(key));
        }
    }

    // ---------------------------------------------------------------- everywhere

    [Then(@"^both refusals are recorded in the audit log$")]
    public async Task ThenBothRefusalsAreRecorded()
    {
        var refused = (await context.JobStorage.QueryAuditAsync(new AuditQuery())).Items.Where(e => !e.Succeeded).ToList();
        var id = _jobs["charge-card"].ToString();
        refused.ShouldContain(e => e.Source == DashboardActions.Source && e.Action == "retry" && e.Target == id && e.Actor == "ops-user@example.com");
        refused.ShouldContain(e => e.Source == "mcp" && e.Action == McpToolNames.RetryJob && e.Target == id && e.Actor == CronlynTestContext.McpAgentName);
        refused.Count.ShouldBe(2);
    }

    [Then(@"^""([^""]+)"" is still dead-lettered$")]
    public async Task ThenIsStillDeadLettered(string name)
    {
        var job = _jobs.TryGetValue(name, out var id) ? await context.Scheduler.GetJobAsync(id) : await context.FindLatestJobAsync(name);
        (job!.State, job.Attempt).ShouldBe((JobState.DeadLettered, 1));
    }

    [Then(@"^the dashboard's executions and ""list_jobs"" show ""([^""]+)"" but not ""([^""]+)""$")]
    public async Task ThenListsShowOnly(string visible, string hidden)
    {
        var html = await (await dashboard.GetAsync("/cronlyn/runs", "ops-user@example.com;ops")).Content.ReadAsStringAsync();
        html.ShouldContain($"data-job-id=\"{_jobs[visible]}\"");
        html.ShouldNotContain($"data-job-id=\"{_jobs[hidden]}\"");
        (await dashboard.GetAsync($"/cronlyn/executions/{_jobs[hidden]}", "ops-user@example.com;ops")).Content.ReadAsStringAsync().Result
            .ShouldContain("not found");

        var list = (await context.CallMcpToolAsync(McpToolNames.ListJobs)).StructuredContent!.Value.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("id").GetString()).ToList();
        list.ShouldContain(_jobs[visible].ToString());
        list.ShouldNotContain(_jobs[hidden].ToString());
    }

    // ---------------------------------------------------------------- the audit page (Dashboard.feature)

    [Given(@"^both jobs were retried from code$")]
    public async Task GivenBothJobsWereRetriedFromCode()
    {
        foreach (var (name, _) in _deadLettered)
        {
            var id = await JobAsync(name);
            await context.Scheduler.RetryAsync(id);
        }

        await context.RunPendingAsync(); // they fail again
    }

    [When(@"^a user in the role ""([^""]+)"" opens the audit page$")]
    public async Task WhenAUserOpensTheAuditPage(string role)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetAuthorized("auditor@example.com").SetRoles(role);
        await dashboard.RenderAsync<Cronlyn.Dashboard.Internal.Pages.AuditPage>();
    }

    [Then(@"^the page lists the retry of ""([^""]+)"" but not the retry of ""([^""]+)""$")]
    public void ThenThePageListsTheRetryOfOnly(string visible, string hidden)
    {
        var markup = dashboard.Page!.Markup;
        markup.ShouldContain(_jobs[visible].ToString());
        markup.ShouldNotContain(_jobs[hidden].ToString());
    }

    [Then(@"^""Retry all"" on the dead-lettered jobs counts ""([^""]+)"" only$")]
    public async Task ThenRetryAllCountsOnly(string name)
    {
        var actions = (await dashboard.BunitAsync()).Services.GetRequiredService<DashboardActions>();
        (await actions.CountChangeableAsync(BulkKind.Retry, new JobQuery { States = [JobState.DeadLettered] })).ShouldBe(1);
        (await context.Scheduler.GetJobAsync(_jobs[name]))!.State.ShouldBe(JobState.DeadLettered);
    }

    // ---------------------------------------------------------------- approvals in code

    [When(@"^a user in the role ""([^""]+)"" approves it with ApprovalService$")]
    public async Task WhenAUserApprovesItWithApprovalService(string role)
        => _refusal = await Should.ThrowAsync<CronlynException>(async () => await (await ApprovalsAsync()).ApproveAsync(_approval!.Id, User("carol", role)));

    [Then(@"^the approval is refused with code ""([^""]+)""$")]
    public void ThenTheApprovalIsRefusedWithCode(string code) => ((CronlynException)(_refusal ?? context.LastException)!).Code.ShouldBe(code);

    [Then(@"^the request is still pending and the refusal is recorded in the audit log$")]
    public async Task ThenTheRequestIsStillPending()
    {
        (await (await ApprovalsAsync()).GetAsync(_approval!.Id))!.State.ShouldBe(ApprovalState.Pending);
        var entry = (await context.JobStorage.QueryAuditAsync(new AuditQuery { Action = "approve" })).Items.ShouldHaveSingleItem();
        (entry.Actor, entry.Target, entry.Succeeded).ShouldBe(("carol", _approval.Id.ToString(CultureInfo.InvariantCulture), false));
        entry.Result!.ShouldContain(CronlynErrorCodes.ApprovalForbidden);
    }

    [Then(@"^only a user in the role ""([^""]+)"" can approve a request$")]
    public async Task ThenOnlyAUserInTheRoleCanApprove(string role)
    {
        var request = await (await ApprovalsAsync()).RequestAsync(new NewApprovalRequest { Source = "mcp", RequestedBy = "agent", Action = "delete_job", Target = "nightly-report" });
        (await Should.ThrowAsync<CronlynException>(async () => await (await ApprovalsAsync()).ApproveAsync(request.Id, User("bob", "ops"))))
            .Code.ShouldBe(CronlynErrorCodes.ApprovalForbidden);
        (await (await ApprovalsAsync()).ApproveAsync(request.Id, User("alice", role))).State.ShouldBe(ApprovalState.Approved);
    }

    // ---------------------------------------------------------------- helpers

    private static CronlynPermissions Permissions(string names)
        => names.Split(',').Aggregate(CronlynPermissions.None, (p, name) => p | (CronlynAuthorization.Parse(name) ?? throw new ArgumentException(name)));

    private static ClaimsPrincipal User(string name, string role)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, role)], "Test"));

    /// <summary>The first node's <see cref="ApprovalService"/> (registered as AddWorkflow and AddMcp do), as code calls it.</summary>
    private async Task<ApprovalService> ApprovalsAsync()
    {
        if (!context.IsStarted)
        {
            context.ServiceConfiguration.Add(services => services.TryAddScoped(ApprovalService.Create));
        }

        return (await context.EnsureStartedAsync()).Services.GetRequiredService<ApprovalService>();
    }

    /// <summary>Runs a dashboard action in a scope of the TestServer app authenticated as <paramref name="user"/>, as a circuit is.</summary>
    private async Task DashboardAsAsync(string user, Func<DashboardActions, Task> act)
    {
        var app = await dashboard.AppAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var authentication = (IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        authentication.SetAuthenticationState(Task.FromResult(new AuthenticationState(TestUserHandler.Principal(user))));
        await act(scope.ServiceProvider.GetRequiredService<DashboardActions>());
    }

    private (string Name, string Value) Bearer(string key) => ("Authorization", "Bearer " + context.ApiKeyValues[key]);

    private (string Name, string Value) KeyHeader(string key) => (CronlynApiKeys.Header, context.ApiKeyValues[key]);

    private async Task ShouldBeAcceptedAsync(string key)
    {
        foreach (var header in new[] { Bearer(key), KeyHeader(key) })
        {
            using var response = await CallAsync(McpToolNames.ListJobs, [], header);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{key} in {header.Name}");
        }
    }

    /// <summary>A raw MCP <c>tools/call</c> (stateless server: no initialize needed) with only <paramref name="credentials"/>, no test-agent token.</summary>
    private async Task<HttpResponseMessage> CallAsync(string tool, Dictionary<string, object?> arguments, (string Name, string Value) credentials)
    {
        using var http = await context.CreateMcpHttpClientAsync(token: null);
        using var request = new HttpRequestMessage(HttpMethod.Post, context.McpPattern)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.TryAddWithoutValidation(credentials.Name, credentials.Value);
        var response = await http.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    private static class StatusCodes
    {
        public const int Forbidden = 403;
    }

    internal async Task EnsureDeadLetteredAsync()
    {
        if (_deadLettered.Count > 0)
        {
            await JobAsync(_deadLettered[0].Name);
        }
    }
}
