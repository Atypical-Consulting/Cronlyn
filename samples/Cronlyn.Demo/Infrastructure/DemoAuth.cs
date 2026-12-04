using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

namespace Cronlyn.Demo;

/// <summary>
/// DEV-ONLY authentication for the demo. Two schemes behind one default:
/// <list type="bullet">
/// <item>a static bearer token (<c>Demo:Mcp:Token</c>) for MCP clients, accepted from the local machine only;</item>
/// <item>a cookie for the browser, set by the home page's "Sign in as the demo approver" button, so you can approve from the dashboard.</item>
/// </list>
/// A real app uses its own scheme (JWT bearer, Entra ID, ASP.NET Core Identity...). Never deploy this.
/// </summary>
public static class DemoAuth
{
    public const string TokenScheme = "DemoToken";
    public const string Approver = "demo-approver";
    public const string Agent = "demo-agent";

    public static void AddDemoAuth(this WebApplicationBuilder builder)
    {
        builder.Services.AddAuthentication(o => o.DefaultScheme = "Demo")
            .AddPolicyScheme("Demo", null, o =>
            {
                o.ForwardDefaultSelector = context => context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal)
                    ? TokenScheme
                    : CookieAuthenticationDefaults.AuthenticationScheme;

                // MCP clients without a token get 401 with WWW-Authenticate: Bearer, not a redirect to a login page.
                o.ForwardChallenge = TokenScheme;
            })
            .AddCookie()
            .AddScheme<AuthenticationSchemeOptions, DemoTokenHandler>(TokenScheme, null);

        builder.Services.AddAuthorization(o =>
        {
            o.AddPolicy("CronlynOperator", p => p.RequireRole("operator"));
            o.AddPolicy("CronlynAdmin", p => p.RequireRole("admin"));
        });
    }

    /// <summary>The token MCP clients send; <c>Demo:Mcp:Token</c>, or a random one per run when it is empty.</summary>
    public static string Token(IConfiguration configuration) => configuration["Demo:Mcp:Token"] is { Length: > 0 } token ? token : RandomToken.Value;

    private static readonly Lazy<string> RandomToken = new(() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));

    public static void MapDemoSignIn(this WebApplication app)
    {
        // The approver: CronlynApprover is the role workflow approval steps and MCP approval requests require by default.
        app.MapPost("/demo/sign-in", async (HttpContext http) =>
        {
            Claim[] claims = [new(ClaimTypes.Name, Approver), new(ClaimTypes.Role, "CronlynApprover")];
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

            var remote = Context.Connection.RemoteIpAddress;
            if (remote is not null && !IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote))
            {
                return Task.FromResult(AuthenticateResult.Fail("The demo token is accepted from the local machine only."));
            }

            var expected = Encoding.UTF8.GetBytes(Token(configuration));
            if (!CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim())))
            {
                return Task.FromResult(AuthenticateResult.Fail("Invalid demo token."));
            }

            // operator: jobs:write (GrantWrite), admin: jobs:delete (GrantDelete). Change them with Demo:Mcp:Roles to see CRN-MCP-FORBIDDEN.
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
}
