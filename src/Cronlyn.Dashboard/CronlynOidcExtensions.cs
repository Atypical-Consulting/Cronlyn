using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn;

/// <summary>The OpenID Connect sign-in preset for the dashboard (<c>s.AddOidc(...)</c>).</summary>
public static class CronlynOidcExtensions
{
    /// <summary>
    /// Turnkey sign-in for the dashboard, for apps without their own: OpenID Connect (authorization code with PKCE) under
    /// <paramref name="scheme"/>, kept in a cookie named <c>cronlyn.&lt;scheme&gt;</c>. The dashboard authenticates with that cookie only, so the
    /// app's own default scheme is left as it is. Claims keep their token names (<c>roles</c>, <c>groups</c>, <c>scp</c>): map them with
    /// <see cref="CronlynSecurityBuilder.MapRole"/> (the <c>roles</c> claim), <see cref="CronlynSecurityBuilder.MapScope"/> and
    /// <see cref="CronlynSecurityBuilder.MapClaim"/>. A signed-in user without <c>jobs:read</c> gets HTTP 403.
    /// </summary>
    /// <remarks>In <paramref name="configure"/>, set at least <c>Authority</c>, <c>ClientId</c> and <c>ClientSecret</c>.</remarks>
    public static CronlynSecurityBuilder AddOidc(this CronlynSecurityBuilder security, string scheme, Action<OpenIdConnectOptions> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scheme);
        ArgumentNullException.ThrowIfNull(configure);
        var cookie = $"{scheme}.Cookie";
        security.Services.AddAuthentication()
            .AddCookie(cookie, options =>
            {
                options.Cookie.Name = $"cronlyn.{scheme}";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = true;
                options.ForwardChallenge = scheme;
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            })
            .AddOpenIdConnect(scheme, options =>
            {
                options.SignInScheme = cookie;
                options.ResponseType = "code";
                options.UsePkce = true;
                options.MapInboundClaims = false;
                options.TokenValidationParameters.NameClaimType = "name";
                options.TokenValidationParameters.RoleClaimType = "roles";
                configure(options);
            });
        security.Authorization.DashboardSchemes.Add(cookie);
        return security;
    }
}
