using System.Net;
using Cronlyn;
using Cronlyn.Dashboard;
using Cronlyn.Dashboard.Components;
using DaisyBlazor;
using Microsoft.AspNetCore.Authorization;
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
        public static IEndpointConventionBuilder MapCronlynDashboard(this IEndpointRouteBuilder endpoints, Action<CronlynDashboardOptions>? configure = null)
            => endpoints.MapCronlynDashboard("/cronlyn", configure);

        /// <summary>Maps the dashboard at <paramref name="path"/>.</summary>
        public static IEndpointConventionBuilder MapCronlynDashboard(this IEndpointRouteBuilder endpoints, string path, Action<CronlynDashboardOptions>? configure = null)
        {
            var options = endpoints.ServiceProvider.GetRequiredService<CronlynDashboardOptions>();
            configure?.Invoke(options);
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

            // No forms post to the dashboard: every action goes through the interactive circuit.
            group.MapRazorComponents<App>().AddInteractiveServerRenderMode().DisableAntiforgery();

            if (options.HasPolicy)
            {
                group.RequireAuthorization(new AuthorizationPolicyBuilder().RequireAssertion(context => MeetsAnyPolicyAsync(context, options)).Build());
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

        /// <summary>Access needs <see cref="CronlynDashboardOptions.AdminPolicy"/> or <see cref="CronlynDashboardOptions.ViewerPolicy"/>.</summary>
        private static async Task<bool> MeetsAnyPolicyAsync(AuthorizationHandlerContext context, CronlynDashboardOptions options)
        {
            if (context.Resource is not HttpContext http)
            {
                return false;
            }

            var authorization = http.RequestServices.GetRequiredService<IAuthorizationService>();
            foreach (var policy in (string?[])[options.AdminPolicy, options.ViewerPolicy])
            {
                if (policy is not null && (await authorization.AuthorizeAsync(context.User, http, policy)).Succeeded)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>A loopback address, or none at all (in-process, Unix socket, named pipe).</summary>
        internal static bool IsLocal(HttpContext context)
            => context.Connection.RemoteIpAddress is not { } remote
                || IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote);

        private static Task Forbid(HttpContext context)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
    }
}
