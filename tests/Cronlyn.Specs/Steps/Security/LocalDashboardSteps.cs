using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Cronlyn.Specs.Steps.Dashboard;
using Microsoft.AspNetCore.TestHost;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Cronlyn.Specs.Steps.Security;

/// <summary>LocalDashboardWithApiKeys.feature: the dashboard's TestServer app next to API keys, with and without <c>KeepLocalDashboard</c>.</summary>
[Binding]
public sealed class LocalDashboardSteps(CronlynTestContext context, DashboardDriver dashboard, SecuritySteps security)
{
    private HttpStatusCode _status;
    private HttpResponseMessage? _mcp;

    [Given(@"^the security has the API key ""([^""]+)"" with the permissions ""([^""]+)""$")]
    public void GivenTheSecurityHasTheApiKey(string name, string permissions)
        => security.GivenTheApiKeyIsConfigured(name, permissions.Replace(" ", string.Empty, StringComparison.Ordinal));

    [Given(@"^the security keeps the local dashboard$")]
    public void GivenTheSecurityKeepsTheLocalDashboard() => context.ConfigureSecurity(s => s.KeepLocalDashboard = true);

    [Given(@"^the security signs dashboard users in with OpenID Connect$")]
    public void GivenTheSecuritySignsDashboardUsersIn()
        => context.ConfigureSecurity(s => s.AddOidc("Entra", o =>
        {
            o.ClientId = "cronlyn-dashboard";
            o.Configuration = new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://login.example.com/authorize" };
        }));

    [When(@"^a local request opens ""([^""]+)""$")]
    public async Task WhenALocalRequestOpens(string path) => _status = (await dashboard.GetAsync(path, user: null)).StatusCode;

    [When(@"^a request with the header ""([^""]+)"" set to ""([^""]+)"" opens ""([^""]+)""$")]
    public async Task WhenARequestWithTheHeaderOpens(string header, string value, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(header, value);
        _status = (await (await dashboard.AppAsync()).GetTestClient().SendAsync(request)).StatusCode;
    }

    [Then(@"^the dashboard answers (\d+)$")]
    public void ThenTheDashboardAnswers(int status) => ((int)_status).ShouldBe(status);

    [Then(@"^the request is challenged$")]
    public void ThenTheRequestIsChallenged() => _status.ShouldBe(HttpStatusCode.Unauthorized);

    [When(@"^a local request without a key calls the MCP tool ""([^""]+)""$")]
    public async Task WhenALocalRequestWithoutAKeyCallsTheMcpTool(string tool)
    {
        using var http = await context.CreateMcpHttpClientAsync(token: null);
        using var request = new HttpRequestMessage(HttpMethod.Post, context.McpPattern)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments = new { } } }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        _mcp = await http.SendAsync(request);
    }

    [Then(@"^the call is refused with HTTP (\d+)$")]
    public void ThenTheCallIsRefusedWithHttp(int status) => ((int)_mcp.ShouldNotBeNull().StatusCode).ShouldBe(status);

    [When(@"^the app starts$")]
    public async Task WhenTheAppStarts()
    {
        try
        {
            await dashboard.AppAsync();
        }
        catch (InvalidOperationException e)
        {
            context.LastException = e;
        }
    }

    [Then(@"^startup fails with the message ""([^""]+)""$")]
    public void ThenStartupFailsWithTheMessage(string message) => context.LastException.ShouldNotBeNull().Message.ShouldBe(message);
}
