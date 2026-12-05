using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Cronlyn.Specs.Support;

// Owned by the MCP work package.
public sealed partial class CronlynTestContext
{
    public const string McpAgentName = "test-agent";
    public const string McpAgentToken = "test-agent-token";

    /// <summary>A second agent, <c>other-agent</c>, with the same permissions as the test agent.</summary>
    public const string OtherAgentName = "other-agent";
    public const string OtherAgentToken = "other-agent-token";

    private WebApplication? _mcpHost;
    private McpClient? _mcpClient;

    /// <summary>The clock as the MCP host sees it: it tells when a call in that host waits on the clock.</summary>
    public HostClock McpClock => field ??= new HostClock(Clock);

    /// <summary>The permissions granted to the test agent ("jobs:write", "jobs:delete"); every authenticated agent has "jobs:read".</summary>
    public HashSet<string> AgentPermissions { get; } = [];

    /// <summary>The arguments of the last <see cref="CallMcpToolAsync"/>, as JSON.</summary>
    public JsonObject? LastMcpArguments { get; private set; }

    /// <summary>The tool of the last <see cref="CallMcpToolAsync"/>.</summary>
    public string? LastMcpTool { get; private set; }

    /// <summary>The path <c>MapCronlynMcp</c> maps.</summary>
    public string McpPattern { get; set; } = "/cronlyn/mcp";

    /// <summary>The path <c>MapCronlynApi</c> maps, in the same host as the MCP endpoint.</summary>
    public string ApiPattern { get; set; } = "/cronlyn/api";

    /// <summary>The path <c>MapCronlynWebhooks</c> maps in the MCP host; null: the host maps no webhooks.</summary>
    public string? WebhookPattern { get; set; }

    /// <summary>The job types given to <c>ExposeJobs</c>. Null: every job the scenario registered, as a sample app would.</summary>
    public List<string>? McpExposedJobs { get; set; }

    /// <summary>Per job type, configuration the MCP host applies to its registration too (the nodes get theirs from <see cref="RegisterJob"/>).</summary>
    public Dictionary<string, Action<JobBuilder<JsonObject?>>> McpJobConfiguration { get; } = [];

    /// <summary>True: the MCP host does not map the agent's <c>permission</c> claims, so Cronlyn's defaults apply (unless the scenario configures security).</summary>
    public bool McpDefaultPermissions { get; set; }

    /// <summary>Applied to the MCP host's <c>AddSecurity</c> after the defaults (exposed jobs, permission claims): approvals, change cap.</summary>
    public List<Action<CronlynSecurityBuilder>> McpConfiguration { get; } = [];

    /// <summary>Applied to the MCP host's <c>AddCronlynClient</c>, after its own settings.</summary>
    public List<Action<CronlynBuilder>> McpCronlynConfiguration { get; } = [];

    /// <summary>
    /// The web app that hosts the MCP endpoint (in-process <see cref="TestServer"/>), started on first use. It runs Cronlyn in client mode
    /// (it stores jobs, the nodes run them) over the scenario's storage and clock, with a test authentication scheme: a request with the bearer
    /// token <see cref="McpAgentToken"/> is <see cref="McpAgentName"/>, with <c>jobs:read</c> and a <c>permission</c> claim per
    /// <see cref="AgentPermissions"/>, plus <see cref="AgentClaims"/>; <c>cronlyn.Security</c> maps each <c>permission</c> claim to its permission.
    /// </summary>
    public async Task<WebApplication> EnsureMcpHostAsync()
    {
        if (_mcpHost is not null)
        {
            return _mcpHost;
        }

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddLogging(logging => logging.AddProvider(McpLogs).SetMinimumLevel(LogLevel.Trace));
        builder.Services.AddSingleton<TimeProvider>(McpClock);
        builder.Services.AddSingleton(Runs);
        builder.Services.AddSingleton(new TestNodeInfo("mcp"));
        builder.Services.AddSingleton(this);
        builder.Services.AddAuthentication(TestAgentAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAgentAuthenticationHandler>(TestAgentAuthenticationHandler.SchemeName, null);

        var exposed = McpExposedJobs ?? [.. RegisteredJobNames];
        builder.Services.AddCronlynClient(cronlyn =>
        {
            if (Storage is null)
            {
                cronlyn.UseInMemory();
            }
            else
            {
                Storage(cronlyn);
            }

            // Each job as the nodes register it, so its options (a success window, a queue) hold in the host too.
            foreach (var (name, configure) in _jobs)
            {
                cronlyn.AddJob<TestJob, JsonObject?>(name, job =>
                {
                    configure.ForEach(c => c(job));
                    McpJobConfiguration.GetValueOrDefault(name)?.Invoke(job);
                });
            }

            cronlyn.AddMcp();
            cronlyn.AddApi();

            // The agent settings alone (exposed job types, approvals, cap) leave the default permissions as they are.
            ApplySecurity(cronlyn, security =>
            {
                if (!McpDefaultPermissions)
                {
                    foreach (var permission in (CronlynPermissions[])[CronlynPermissions.JobsRead, CronlynPermissions.JobsWrite, CronlynPermissions.JobsDelete])
                    {
                        security.MapClaim("permission", CronlynAuthorization.Name(permission), permission);
                    }
                }

                security.ExposeJobs([.. exposed]);
                McpConfiguration.ForEach(c => c(security));
            });

            ApplyAIToMcpHost(cronlyn);
            McpCronlynConfiguration.ForEach(c => c(cronlyn));
        });

        if (Storage is null)
        {
            builder.Services.RemoveAll<IJobStorage>();
            builder.Services.AddSingleton(ProbedStorage);
        }

        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapCronlynMcp(McpPattern);
        app.MapCronlynApi(ApiPattern);
        if (WebhookPattern is not null)
        {
            app.MapCronlynWebhooks(WebhookPattern);
        }
        await app.StartAsync();
        return _mcpHost = app;
    }

    /// <summary>An HTTP client for the MCP host; authenticated as the test agent unless <paramref name="token"/> says otherwise (null: no credentials).</summary>
    public async Task<HttpClient> CreateMcpHttpClientAsync(string? token = McpAgentToken)
    {
        var http = (await EnsureMcpHostAsync()).GetTestServer().CreateClient();
        if (token is not null)
        {
            http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        }

        return http;
    }

    /// <summary>
    /// The options of every MCP client a scenario connects. Its first request, <c>server/discover</c>, gets no probe timeout of its own (the SDK
    /// default is 5 seconds, in real time): on a loaded run the host's first answer can come later, and a probe that expires once the answer's
    /// headers are sent fails the connection ("POST response completed without a reply") instead of falling back. The 60-second connect timeout
    /// still applies.
    /// </summary>
    public static McpClientOptions McpClientOptions => new() { DiscoverProbeTimeout = Timeout.InfiniteTimeSpan };

    /// <summary>The official MCP client, connected over Streamable HTTP as the test agent.</summary>
    public async Task<McpClient> GetMcpClientAsync()
    {
        if (_mcpClient is not null)
        {
            return _mcpClient;
        }

        var http = await CreateMcpHttpClientAsync();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, McpPattern), TransportMode = HttpTransportMode.StreamableHttp },
            http,
            ownsHttpClient: true);
        return _mcpClient = await McpClient.CreateAsync(transport, McpClientOptions);
    }

    /// <summary>A new MCP client authenticated with <paramref name="token"/> (for example <see cref="OtherAgentToken"/>); the caller disposes it.</summary>
    public async Task<McpClient> CreateMcpClientAsync(string token)
    {
        var http = await CreateMcpHttpClientAsync(token);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, McpPattern), TransportMode = HttpTransportMode.StreamableHttp },
            http,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, McpClientOptions);
    }

    /// <summary>Calls an MCP tool as the test agent. A refused call is a result with <c>IsError</c>, not an exception.</summary>
    /// <summary>
    /// The JSON answer of the last MCP tool call or HTTP API request, so one assertion step checks both: the structured content of a tool
    /// result (refused when it is an error), or the body of a response (its content is buffered once read).
    /// </summary>
    public async Task<JsonObject> LastJsonAsync()
    {
        switch (LastResult)
        {
            case CallToolResult result:
                var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
                result.IsError.ShouldNotBe(true, text);
                return JsonNode.Parse(result.StructuredContent?.GetRawText() ?? text)!.AsObject();
            case HttpResponseMessage response:
                var body = await response.Content.ReadAsStringAsync();
                response.IsSuccessStatusCode.ShouldBeTrue(body);
                return JsonNode.Parse(body)!.AsObject();
            default:
                throw new InvalidOperationException($"The last result is {LastResult?.GetType().Name ?? "null"}, not an MCP result or an HTTP response.");
        }
    }

    public async Task<CallToolResult> CallMcpToolAsync(string tool, IReadOnlyDictionary<string, object?>? arguments = null)
    {
        var client = await GetMcpClientAsync();
        LastMcpTool = tool;
        LastMcpArguments = JsonSerializer.SerializeToNode(arguments ?? new Dictionary<string, object?>())!.AsObject();
        return await client.CallToolAsync(tool, arguments);
    }

    /// <summary>Disposes the MCP client and host. Called after each scenario by the MCP hooks.</summary>
    public async Task DisposeMcpAsync()
    {
        if (_mcpClient is not null)
        {
            await _mcpClient.DisposeAsync();
            _mcpClient = null;
        }

        if (_mcpHost is not null)
        {
            await _mcpHost.StopAsync();
            await _mcpHost.DisposeAsync();
            _mcpHost = null;
        }
    }
}

/// <summary>Authenticates the bearer token <see cref="CronlynTestContext.McpAgentToken"/> as the test agent with its permission claims.</summary>
public sealed class TestAgentAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, CronlynTestContext context)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "TestAgent";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (header.Length == 0)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var name = header == $"Bearer {CronlynTestContext.McpAgentToken}" ? CronlynTestContext.McpAgentName
            : header == $"Bearer {CronlynTestContext.OtherAgentToken}" ? CronlynTestContext.OtherAgentName
            : null;
        if (name is null)
        {
            return Task.FromResult(AuthenticateResult.Fail("Invalid token."));
        }

        Claim[] claims =
        [
            new(ClaimTypes.Name, name),
            new("permission", "jobs:read"),
            .. context.AgentPermissions.Select(p => new Claim("permission", p)),
            .. context.AgentClaims,
        ];
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}
