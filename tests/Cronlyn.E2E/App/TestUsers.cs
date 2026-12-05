using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Cronlyn;
using Microsoft.AspNetCore.Authentication.BearerToken;

namespace E2ESetup;

/// <summary>
/// Test-only sign-in, the way an app issues tokens for the template's bearer-token scheme: users come from configuration
/// (<c>TestUsers:&lt;name&gt;:Password</c> and <c>TestUsers:&lt;name&gt;:Roles</c>). Without that section nothing is mapped, and the
/// app keeps Cronlyn's defaults (no <c>cronlyn.Security</c>).
/// </summary>
public static class TestUsers
{
    /// <summary>Maps the test roles to permissions and accepts the API keys of <c>Cronlyn:ApiKeys</c>, as a user's app would.</summary>
    public static void AddSecurity(CronlynBuilder cronlyn, IConfiguration configuration)
    {
        if (!configuration.GetSection("TestUsers").Exists())
        {
            return;
        }

        cronlyn.AddSecurity(s =>
        {
            s.MapRole("admin", CronlynPermissions.All);
            s.MapRole("viewer", CronlynPermissions.JobsRead | CronlynPermissions.AuditRead);
            s.MapRole("reader", CronlynPermissions.JobsRead);
            s.MapRole("operator", CronlynPermissions.JobsRead | CronlynPermissions.JobsWrite);
            s.MapRole("CronlynApprover", CronlynPermissions.ApprovalsDecide);
            s.AddApiKeys(configuration.GetSection("Cronlyn:ApiKeys"));
        });
    }

    public static void MapTestLogin(this WebApplication app)
    {
        var users = app.Configuration.GetSection("TestUsers");
        if (!users.Exists())
        {
            return;
        }

        app.MapPost("/test-login", (Login login) =>
        {
            var user = users.GetSection(login.User);
            var expected = Encoding.UTF8.GetBytes(user["Password"] ?? "");
            if (expected.Length == 0 || !CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(login.Password)))
            {
                return Results.Unauthorized();
            }

            Claim[] claims = [new(ClaimTypes.Name, login.User), .. (user.GetSection("Roles").Get<string[]>() ?? []).Select(r => new Claim(ClaimTypes.Role, r))];
            return Results.SignIn(
                new ClaimsPrincipal(new ClaimsIdentity(claims, BearerTokenDefaults.AuthenticationScheme)),
                authenticationScheme: BearerTokenDefaults.AuthenticationScheme);
        });
    }

    public sealed record Login(string User, string Password);
}
