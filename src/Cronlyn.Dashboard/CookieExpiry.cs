using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

namespace Cronlyn.Dashboard;

/// <summary>
/// Gives every cookie-authenticated user a claim with the cookie's expiry, so that an open dashboard, whose Blazor circuit never sees the
/// cookie again, stops working when the cookie that opened it expires. Applies to every cookie scheme (the OIDC preset's and the app's own)
/// whose events are not an <c>EventsType</c>; the claim is replaced on every request, so a renewed cookie carries the new expiry.
/// </summary>
internal sealed class CookieExpiry : IPostConfigureOptions<CookieAuthenticationOptions>
{
    public const string ClaimType = "cronlyn.cookie_expires";

    public void PostConfigure(string? name, CookieAuthenticationOptions options)
    {
        var validate = options.Events.OnValidatePrincipal;
        options.Events.OnValidatePrincipal = async context =>
        {
            await validate(context);
            if (context.Principal?.Identity is ClaimsIdentity identity)
            {
                foreach (var stale in identity.FindAll(ClaimType).ToList())
                {
                    identity.RemoveClaim(stale);
                }

                if (context.Properties.ExpiresUtc is { } expires)
                {
                    identity.AddClaim(new Claim(ClaimType, expires.UtcTicks.ToString(CultureInfo.InvariantCulture)));
                }
            }
        };
    }

    /// <summary>When the cookie that authenticated <paramref name="user"/> expires; null for a user not signed in with a cookie.</summary>
    public static DateTimeOffset? Of(ClaimsPrincipal user)
        => long.TryParse(user.FindFirst(ClaimType)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : null;
}
