using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authorization;

namespace E2ESetup;

/// <summary>
/// Test-only sign-in, the way an app issues tokens for the template's bearer-token scheme: users come from configuration
/// (<c>TestUsers:&lt;name&gt;:Password</c> and <c>TestUsers:&lt;name&gt;:Roles</c>). Without that section nothing is mapped.
/// </summary>
public static class TestUsers
{
    public static void AddPolicies(AuthorizationOptions options)
    {
        options.AddPolicy("CronlynAdmin", p => p.RequireRole("admin"));
        options.AddPolicy("CronlynViewer", p => p.RequireRole("viewer"));
        options.AddPolicy("CronlynOperator", p => p.RequireRole("operator"));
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
