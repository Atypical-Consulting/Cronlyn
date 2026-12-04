using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

namespace Cronlyn.Demo;

/// <summary>
/// DEV-ONLY authentication for the demo. Three schemes behind one default:
/// <list type="bullet">
/// <item>a static bearer token (<c>Demo:Mcp:Token</c>) for MCP clients, accepted from the local machine only;</item>
/// <item>a cookie for the browser, set by the home page's "Sign in as the demo approver" button, so you can approve from the dashboard;</item>
/// <item>for the dashboard only, a request from the local machine without that cookie is signed in as <see cref="Operator"/>.</item>
/// </list>
/// <see cref="Permissions"/> maps their roles to Cronlyn permissions. Once <c>cronlyn.Security</c> is configured, the dashboard no longer
/// trusts local requests by itself; the third scheme keeps the demo's "open /cronlyn and retry" experience, and says so in a name the audit
/// log records. "The local machine" becomes any visitor when <c>Demo:TrustNonLocalVisitors</c> is on (<see cref="DemoVisitors"/>), for the
/// container image and Codespaces only. A real app uses its own scheme (JWT bearer, Entra ID, ASP.NET Core Identity...). Never deploy this.
/// </summary>
public static class DemoAuth
{
    public const string TokenScheme = "DemoToken";
    public const string Approver = "demo-approver";
    public const string Agent = "demo-agent";
    public const string Operator = "demo-operator";
    private const string LocalScheme = "DemoLocal";

    /// <summary>
    /// The demo's permissions: <c>operator</c> reads, changes jobs and reads the audit log, <c>admin</c> deletes, <c>CronlynApprover</c>
    /// decides approvals. The MCP token has <c>operator</c> and <c>admin</c> (<c>Demo:Mcp:Roles</c>), local dashboard visitors too, and the
    /// demo approver all three.
    /// </summary>
    public static void Permissions(CronlynSecurityBuilder security) => security
        .MapRole("operator", CronlynPermissions.JobsRead | CronlynPermissions.JobsWrite | CronlynPermissions.AuditRead)
        .MapRole("admin", CronlynPermissions.JobsDelete)
        .MapRole(ApprovalService.DefaultApproverRole, CronlynPermissions.ApprovalsDecide);

    public static void AddDemoAuth(this WebApplicationBuilder builder)
    {
        builder.Services.AddAuthentication(o => o.DefaultScheme = "Demo")
            .AddPolicyScheme("Demo", null, o =>
            {
                o.ForwardDefaultSelector = context =>
                    context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal) ? TokenScheme
                    : IsDashboard(context.Request.Path) ? LocalScheme
                    : CookieAuthenticationDefaults.AuthenticationScheme;

                // MCP clients without a token get 401 with WWW-Authenticate: Bearer, not a redirect to a login page.
                o.ForwardChallenge = TokenScheme;
            })
            .AddCookie()
            .AddScheme<AuthenticationSchemeOptions, DemoTokenHandler>(TokenScheme, null)
            .AddScheme<AuthenticationSchemeOptions, LocalOperatorHandler>(LocalScheme, null);
        builder.Services.AddAuthorization();
    }

    /// <summary>The dashboard's pages and Blazor circuit, not the MCP endpoint under the same prefix.</summary>
    private static bool IsDashboard(PathString path) => path.StartsWithSegments("/cronlyn", StringComparison.OrdinalIgnoreCase) && !path.StartsWithSegments("/cronlyn/mcp", StringComparison.OrdinalIgnoreCase);

    /// <summary>The local machine, or any visitor when <c>Demo:TrustNonLocalVisitors</c> is on (containers, Codespaces; see <see cref="DemoVisitors"/>).</summary>
    private static bool IsLocal(HttpContext context)
        => DemoVisitors.IsTrusted(context.Connection.RemoteIpAddress, context.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>(DemoVisitors.TrustNonLocalVisitorsKey));

    /// <summary>The token MCP clients send; <c>Demo:Mcp:Token</c>, or a random one per run when it is empty.</summary>
    public static string Token(IConfiguration configuration) => configuration["Demo:Mcp:Token"] is { Length: > 0 } token ? token : RandomToken.Value;

    private static readonly Lazy<string> RandomToken = new(() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));

    public static void MapDemoSignIn(this WebApplication app)
    {
        // The approver: the role CronlynApprover, mapped to approvals:decide in Permissions.
        app.MapPost("/demo/sign-in", async (HttpContext http) =>
        {
            // From the local machine only, like the token and the local operator: a remote visitor never gets the approver's roles.
            if (!IsLocal(http))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            // The approver also keeps what a local visitor can do in the dashboard (see Permissions).
            Claim[] claims = [new(ClaimTypes.Name, Approver), new(ClaimTypes.Role, ApprovalService.DefaultApproverRole), new(ClaimTypes.Role, "operator"), new(ClaimTypes.Role, "admin")];
            await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, "cookie")));
            var returnUrl = http.Request.HasFormContentType ? http.Request.Form["returnUrl"].ToString() : "";
            return Results.LocalRedirect(IsLocalPath(returnUrl) ? returnUrl : "/cronlyn/approvals");
        });
        app.MapPost("/demo/sign-out", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/");
        });
    }

    /// <summary>A path on this site ("/x", not "//host" or "/\\host"): no open redirect.</summary>
    private static bool IsLocalPath(string url) => url is "/" or ['/', not '/' and not '\\', ..];

    private sealed class DemoTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IConfiguration configuration)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            if (!IsLocal(Context))
            {
                return Task.FromResult(AuthenticateResult.Fail("The demo token is accepted from the local machine only."));
            }

            var expected = Encoding.UTF8.GetBytes(Token(configuration));
            if (!CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim())))
            {
                return Task.FromResult(AuthenticateResult.Fail("Invalid demo token."));
            }

            // operator: jobs:read and jobs:write, admin: jobs:delete (see Permissions). Change them with Demo:Mcp:Roles to see CRN-MCP-FORBIDDEN.
            var roles = configuration.GetSection("Demo:Mcp:Roles").Get<string[]>() ?? ["operator", "admin"];
            Claim[] claims = [new(ClaimTypes.Name, Agent), .. roles.Select(r => new Claim(ClaimTypes.Role, r))];
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            Response.Headers.WWWAuthenticate = "Bearer";
            return Task.CompletedTask;
        }
    }

    /// <summary>The dashboard's scheme: the approver cookie when there is one, else <see cref="Operator"/> for a local request, else nobody.</summary>
    private sealed class LocalOperatorHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var cookie = await Context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (cookie.Succeeded)
            {
                return cookie;
            }

            if (!IsLocal(Context))
            {
                return AuthenticateResult.NoResult();
            }

            Claim[] claims = [new(ClaimTypes.Name, Operator), new(ClaimTypes.Role, "operator"), new(ClaimTypes.Role, "admin")];
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name));
        }
    }
}
