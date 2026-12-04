using Cronlyn.Dashboard;
using Microsoft.AspNetCore.Routing;

namespace Microsoft.Extensions.DependencyInjection
{
    public static class CronlynDashboardServiceCollectionExtensions
    {
        /// <summary>Adds the dashboard's services (Blazor Server components, live updates).</summary>
        public static IServiceCollection AddCronlynDashboard(this IServiceCollection services) => throw new NotImplementedException();
    }
}

namespace Microsoft.AspNetCore.Builder
{
    public static class CronlynDashboardEndpointExtensions
    {
        /// <summary>Maps the dashboard at <c>/cronlyn</c>.</summary>
        public static IEndpointConventionBuilder MapCronlynDashboard(this IEndpointRouteBuilder endpoints, Action<CronlynDashboardOptions>? configure = null)
            => endpoints.MapCronlynDashboard("/cronlyn", configure);

        /// <summary>Maps the dashboard at <paramref name="path"/>.</summary>
        public static IEndpointConventionBuilder MapCronlynDashboard(this IEndpointRouteBuilder endpoints, string path, Action<CronlynDashboardOptions>? configure = null)
            => throw new NotImplementedException();
    }
}
