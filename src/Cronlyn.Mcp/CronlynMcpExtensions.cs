using Cronlyn.Mcp;
using Microsoft.AspNetCore.Routing;

namespace Cronlyn
{
    public static class CronlynMcpExtensions
    {
        /// <summary>Adds the MCP server's tools, permissions and audit.</summary>
        public static CronlynBuilder AddMcp(this CronlynBuilder cronlyn, Action<CronlynMcpOptions>? configure = null)
            => throw new NotImplementedException();
    }
}

namespace Microsoft.AspNetCore.Builder
{
    public static class CronlynMcpEndpointExtensions
    {
        /// <summary>Maps the MCP endpoint (Streamable HTTP), which always requires an authenticated caller.</summary>
        public static IEndpointConventionBuilder MapCronlynMcp(this IEndpointRouteBuilder endpoints, string pattern = "/cronlyn/mcp")
            => throw new NotImplementedException();
    }
}
