using System.Net;
using Cronlyn;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Internal;
using DaisyBlazor;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Cronlyn
{
    /// <summary>Registers the dashboard (<c>cronlyn.AddDashboard()</c>).</summary>
    public static class CronlynDashboardExtensions
    {
        /// <summary>Adds the dashboard's services (Blazor Server components, live updates); map it with <c>app.MapCronlynDashboard()</c>.</summary>
        public static CronlynBuilder AddDashboard(this CronlynBuilder cronlyn)
        {
            ArgumentNullException.ThrowIfNull(cronlyn);
            var services = cronlyn.Services;
            services.AddRazorComponents().AddInteractiveServerComponents();
            services.AddAuthorizationCore();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<CookieAuthenticationOptions>, CookieExpiry>());
            services.AddCronlynDashboardComponents();
            return cronlyn;
        }
    }
}

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>The dashboard's component services.</summary>
    internal static class CronlynDashboardServiceCollectionExtensions
    {
        /// <summary>What the dashboard's components need, without the Blazor hosting (bUnit registers its own).</summary>
        internal static IServiceCollection AddCronlynDashboardComponents(this IServiceCollection services)
        {
            services.TryAddSingleton<CronlynDashboardOptions>();
            services.TryAddScoped<DashboardActions>();
            services.TryAddScoped(ApprovalService.Create);
            services.AddDaisyBlazor(); // the toast service and the dialogs' script; harmless when the host app registers it too
            return services;
        }
    }
}

namespace Microsoft.AspNetCore.Builder
{
    /// <summary>Maps the dashboard (<c>MapCronlynDashboard</c>).</summary>
    public static class CronlynDashboardEndpointExtensions
    {
        /// <summary>
        /// Maps the dashboard at <paramref name="path"/>. With <c>cronlyn.AddSecurity(...)</c>, it needs an authenticated user with
        /// <c>jobs:read</c>; without, or with <c>KeepLocalDashboard</c>, it answers local requests only.
        /// </summary>
        /// <exception cref="InvalidOperationException">Cronlyn, or its dashboard (<c>cronlyn.AddDashboard()</c>), is not registered.</exception>
        public static IEndpointConventionBuilder MapCronlynDashboard(this IEndpointRouteBuilder endpoints, string path = "/cronlyn")
            => MapCronlynDashboard(endpoints, options => options.Path = path);

        /// <summary>
        /// Maps the dashboard with its options: its path, and the stylesheets and theme it takes from the host. Access is the same as with
        /// <see cref="MapCronlynDashboard(IEndpointRouteBuilder, string)"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">Cronlyn, or its dashboard (<c>cronlyn.AddDashboard()</c>), is not registered.</exception>
        public static IEndpointConventionBuilder MapCronlynDashboard(this IEndpointRouteBuilder endpoints, Action<CronlynDashboardOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            ArgumentNullException.ThrowIfNull(configure);
            CronlynRegistration.EnsureRegistered(endpoints.ServiceProvider, nameof(MapCronlynDashboard));
            var options = endpoints.ServiceProvider.GetService<CronlynDashboardOptions>()
                ?? throw new InvalidOperationException("The Cronlyn dashboard is not registered: call cronlyn.AddDashboard() in AddCronlyn.");
            configure(options);
            options.Path = "/" + options.Path.Trim('/');

            var group = endpoints.MapGroup(options.Path);

            // The Blazor script and the dashboard's stylesheet are static web assets. Serving them under the dashboard's path
            // (relative to its <base href>) means the host app does not have to call MapStaticAssets itself.
            var environment = endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>();
            var manifest = Path.Combine(AppContext.BaseDirectory, $"{environment.ApplicationName}.staticwebassets.endpoints.json");
            if (File.Exists(manifest))
            {
                group.MapStaticAssets(manifest);
            }

            // No forms post to the dashboard: every action goes through the interactive circuit, whose hub is authorized like the pages.
            group.MapRazorComponents<App>().AddInteractiveServerRenderMode().DisableAntiforgery();

            var authorization = endpoints.ServiceProvider.GetRequiredService<CronlynAuthorization>();
            if (authorization is { KeepLocalDashboard: true, DashboardSchemes.Count: > 0 })
            {
                throw new InvalidOperationException("KeepLocalDashboard cannot be combined with a dashboard sign-in");
            }

            if (authorization.IsConfigured && !authorization.KeepLocalDashboard)
            {
                // Never the local-only shortcut once Security is configured, whatever address the request comes from.
                var policy = new AuthorizationPolicyBuilder([.. authorization.DashboardSchemes])
                    .RequireAuthenticatedUser()
                    .RequireAssertion(context => authorization.GetPermissions(context.User).HasFlag(CronlynPermissions.JobsRead))
                    .Build();
                group.RequireAuthorization(policy);
            }
            else
            {
                // KeepLocalDashboard lands here too: the endpoint admits local requests only, whatever the permission model says.
                ((IEndpointConventionBuilder)group).Add(endpoint =>
                {
                    if (endpoint.RequestDelegate is { } next)
                    {
                        endpoint.RequestDelegate = context => IsLocal(context) ? next(context) : ForbidAsync(context);
                    }
                });
            }

            return group;
        }

        /// <summary>
        /// A loopback address, or none at all (in-process, Unix socket, named pipe), for a loopback host name, and not relayed by a proxy.
        /// A request with forwarding headers came through a reverse proxy, even one on this machine or after <c>UseForwardedHeaders</c>
        /// rewrote its address. Another host name than <c>localhost</c> or a loopback IP is a DNS rebinding attempt from a web page.
        /// </summary>
        internal static bool IsLocal(HttpContext context)
            => (context.Connection.RemoteIpAddress is not { } remote || IsLoopback(remote))
                && !ForwardingHeaders.Any(context.Request.Headers.ContainsKey)
                && (context.Request.Host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                    || (IPAddress.TryParse(context.Request.Host.Host, out var host) && IsLoopback(host)));

        private static readonly string[] ForwardingHeaders = ["X-Forwarded-For", "X-Forwarded-Host", "X-Original-For", "X-Real-IP", "Forwarded"];

        private static bool IsLoopback(IPAddress address) => IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

        private static Task ForbidAsync(HttpContext context)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
    }
}
