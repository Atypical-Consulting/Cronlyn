using System.Net;
using Cronlyn;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Components;
using DaisyBlazor;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Registers the dashboard's services (<c>AddCronlynDashboard</c>).</summary>
    public static class CronlynDashboardServiceCollectionExtensions
    {
        /// <summary>Adds the dashboard's services (Blazor Server components, live updates).</summary>
        public static IServiceCollection AddCronlynDashboard(this IServiceCollection services)
        {
            services.AddRazorComponents().AddInteractiveServerComponents();
            services.AddAuthorizationCore();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<CookieAuthenticationOptions>, CookieExpiry>());
            return services.AddCronlynDashboardComponents();
        }

        /// <summary>What the dashboard's components need, without the Blazor hosting (bUnit registers its own).</summary>
        internal static IServiceCollection AddCronlynDashboardComponents(this IServiceCollection services)
        {
            services.AddDaisyBlazor();
            services.TryAddSingleton<CronlynDashboardOptions>();
            services.TryAddScoped<DashboardActions>();
            services.TryAddScoped<ApprovalService>();
            return services;
        }
    }
}

namespace Microsoft.AspNetCore.Builder
{
    /// <summary>Maps the dashboard (<c>MapCronlynDashboard</c>).</summary>
    public static class CronlynDashboardEndpointExtensions
    {
        /// <summary>Maps the dashboard at <c>/cronlyn</c>.</summary>
        public static IEndpointConventionBuilder MapCronlynDashboard(this IEndpointRouteBuilder endpoints)
            => endpoints.MapCronlynDashboard("/cronlyn");

        /// <summary>
        /// Maps the dashboard at <paramref name="path"/>. With <c>cronlyn.Security(...)</c>, it needs an authenticated user with <c>jobs:read</c>;
        /// without, it answers local requests only.
        /// </summary>
        public static IEndpointConventionBuilder MapCronlynDashboard(this IEndpointRouteBuilder endpoints, string path)
        {
            var options = endpoints.ServiceProvider.GetRequiredService<CronlynDashboardOptions>();
            options.Path = "/" + path.Trim('/');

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
            if (authorization.IsConfigured)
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
                ((IEndpointConventionBuilder)group).Add(endpoint =>
                {
                    if (endpoint.RequestDelegate is { } next)
                    {
                        endpoint.RequestDelegate = context => IsLocal(context) ? next(context) : Forbid(context);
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

        private static Task Forbid(HttpContext context)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
    }
}
