using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Bunit;
using Bunit.TestDoubles;
using Cronlyn.Api;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Internal.Pages;
using Cronlyn.Mcp;
using Cronlyn.Specs.Regression;
using Cronlyn.Specs.Steps.Dashboard;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.Security;

/// <summary>
/// Security.feature, the security review's fixes: API keys only on the MCP endpoint, the dashboard's local-only shortcut, and the
/// revalidation of an open dashboard's user (through bUnit, on the fake clock).
/// </summary>
[Binding]
public sealed class HardeningSteps(CronlynTestContext context, DashboardDriver dashboard) : IDisposable
{
    private const string User = "ops-user@example.com";
    private readonly HashSet<string> _revoked = [];
    private WebApplication? _app;
    private string? _key;
    private readonly Dictionary<string, HttpStatusCode> _answers = [];
    private bool _mcpAccepted;

    // ---------------------------------------------------------------- API keys only on the MCP endpoint

    [Given(@"^an app whose only authentication scheme is Cronlyn's API keys, with the key ""([^""]+)"" for ""([^""]+)""$")]
    public async Task GivenAnApiKeyOnlyApp(string name, string permissions)
    {
        _key = CronlynApiKeys.NewKey();
        _app = await SecurityRegressionTests.WebAppAsync(SecurityRegressionTests.ApiKeys((name, _key, permissions)), security: null);
    }

    [When(@"^a client sends the key ""[^""]+"" to the dashboard, to an endpoint of the app, to the MCP endpoint and to the HTTP API$")]
    public async Task WhenAClientSendsTheKeyEverywhere()
    {
        var http = _app!.GetTestClient();
        http.DefaultRequestHeaders.Add(CronlynApiKeys.Header, _key);
        foreach (var path in (string[])["/cronlyn", "/app", "/cronlyn/api/v1/jobs"])
        {
            _answers[path] = (await http.GetAsync(path)).StatusCode;
        }

        await using var mcp = await SecurityRegressionTests.McpClientAsync(_app!, _key!);
        _mcpAccepted = (await mcp.ListToolsAsync()).Any(t => t.Name == McpToolNames.ListJobs);
    }

    [Then(@"^the dashboard and the app's endpoint refuse it with HTTP 401$")]
    public void ThenTheDashboardAndTheAppRefuseIt()
    {
        _answers["/cronlyn"].ShouldBe(HttpStatusCode.Unauthorized);
        _answers["/app"].ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Then(@"^the MCP endpoint and the HTTP API accept it$")]
    public void ThenTheMcpEndpointAndTheApiAcceptIt()
    {
        _mcpAccepted.ShouldBeTrue();
        _answers["/cronlyn/api/v1/jobs"].ShouldBe(HttpStatusCode.OK);
    }

    // ---------------------------------------------------------------- the local-only shortcut

    [When(@"^a loopback request to ""([^""]+)"" carries the header ""([^"":]+): ([^""]+)""$")]
    public async Task WhenALoopbackRequestCarriesTheHeader(string path, string header, string value)
    {
        var server = (await dashboard.AppAsync()).GetTestServer();
        var http = await server.SendAsync(request =>
        {
            request.Request.Method = HttpMethods.Get;
            request.Request.Path = path;
            request.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
            if (header is "Host")
            {
                request.Request.Host = new HostString(value);
            }
            else
            {
                request.Request.Headers[header] = value;
            }
        });
        dashboard.Response = new HttpResponseMessage((HttpStatusCode)http.Response.StatusCode);
    }

    // ---------------------------------------------------------------- an open dashboard's user

    [Given(@"^the app revalidates dashboard users every minute with a check of its own$")]
    public void GivenTheAppRevalidatesDashboardUsers()
        => context.ConfigureSecurity(s =>
        {
            s.DashboardRevalidationInterval = TimeSpan.FromMinutes(1);
            s.RevalidateDashboardUser((user, services, _) => Task.FromResult(!_revoked.Contains(user.Identity!.Name!)));
        });

    [Given(@"^a user in the role ""([^""]+)"" has the dashboard open$")]
    public async Task GivenAUserHasTheDashboardOpen(string role)
    {
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetAuthorized(User).SetRoles(role);
        await dashboard.RenderAsync<Home>();
    }

    [Given(@"^a user in the role ""([^""]+)"" whose sign-in cookie expires in (\d+) minutes has the dashboard open$")]
    public async Task GivenAUserWhoseCookieExpiresHasTheDashboardOpen(string role, int minutes)
    {
        var claims = await SignInWithACookieAsync(role, TimeSpan.FromMinutes(minutes));
        claims.ShouldContain(c => c.Type == CookieExpiry.ClaimType, "The dashboard stamps a cookie's expiry on its user.");
        await dashboard.BunitAsync();
        dashboard.Authorization!.SetAuthorized(User).SetRoles(role).SetClaims([.. claims.Where(c => c.Type == CookieExpiry.ClaimType)]);
        await dashboard.RenderAsync<Home>();
    }

    [When(@"^the app revokes the user$")]
    public void WhenTheAppRevokesTheUser() => _revoked.Add(User);

    [Then(@"^the open dashboard refuses the user's retry of ""([^""]+)""$")]
    public async Task ThenTheOpenDashboardRefusesTheRetry(string name)
    {
        var job = (await context.FindLatestJobAsync(name))!;
        var actions = (await dashboard.BunitAsync()).Services.GetRequiredService<DashboardActions>();
        await Should.ThrowAsync<UnauthorizedAccessException>(() => actions.RetryAsync(job.Id));
        (await context.Scheduler.GetJobAsync(job.Id))!.State.ShouldBe(JobState.DeadLettered);
    }

    [Then(@"^it reloads the page so the user signs in again$")]
    public async Task ThenItReloadsThePage()
    {
        var navigation = (await dashboard.BunitAsync()).Services.GetRequiredService<BunitNavigationManager>();
        dashboard.Page!.WaitForAssertion(() => navigation.History.ShouldContain(h => h.Options.ForceLoad));
    }

    /// <summary>Signs in through a cookie scheme of an app with the dashboard's services, and returns the claims the cookie authenticates.</summary>
    private async Task<IReadOnlyList<Claim>> SignInWithACookieAsync(string role, TimeSpan lifetime)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.ExpireTimeSpan = lifetime;
            o.TimeProvider = context.Clock;
        });
        builder.Services.AddCronlynClient(cronlyn =>
        {
            cronlyn.UseInMemory();
            cronlyn.AddDashboard();
        });
        await using var app = builder.Build();
        app.MapGet("/signin", (HttpContext http) => http.SignInAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, User), new Claim(ClaimTypes.Role, role)], CookieAuthenticationDefaults.AuthenticationScheme))));
        app.MapGet("/me", (HttpContext http) => http.User.Claims.Select(c => new[] { c.Type, c.Value })).RequireAuthorization();
        await app.StartAsync();

        var client = app.GetTestClient();
        var cookie = (await client.GetAsync("/signin")).Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        using var request = new HttpRequestMessage(HttpMethod.Get, "/me");
        request.Headers.Add("Cookie", cookie);
        var claims = JsonSerializer.Deserialize<string[][]>(await (await client.SendAsync(request)).Content.ReadAsStringAsync())!;
        return [.. claims.Select(c => new Claim(c[0], c[1]))];
    }

    public void Dispose() => _app?.DisposeAsync().AsTask().GetAwaiter().GetResult();
}
