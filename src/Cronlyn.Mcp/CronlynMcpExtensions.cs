using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Mcp;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cronlyn
{
    public static class CronlynMcpExtensions
    {
        /// <summary>Adds the MCP server's tools, permissions and audit.</summary>
        public static CronlynBuilder AddMcp(this CronlynBuilder cronlyn, Action<CronlynMcpOptions>? configure = null)
        {
            var options = new CronlynMcpOptions();
            configure?.Invoke(options);
            cronlyn.Services.AddSingleton(options);
            cronlyn.Services.AddAuthorization();
            cronlyn.Services
                .AddMcpServer()
                .WithHttpTransport(http => http.Stateless = true)
                .WithTools<CronlynMcpTools>(CronlynMcpTools.SerializerOptions)
                .WithRequestFilters(filters => filters.AddCallToolFilter(next => (request, cancellationToken) =>
                    InvokeAsync(next, request, cancellationToken)));
            return cronlyn;
        }

        /// <summary>Every call: sets the actor, checks the permission, turns Cronlyn errors into tool errors, and audits the tools that change something.</summary>
        private static async ValueTask<CallToolResult> InvokeAsync(
            McpRequestHandler<CallToolRequestParams, CallToolResult> next,
            RequestContext<CallToolRequestParams> request,
            CancellationToken cancellationToken)
        {
            var services = request.Services ?? throw new InvalidOperationException("The MCP request has no service provider.");
            var tool = request.Params?.Name ?? "";
            var user = request.User ?? new ClaimsPrincipal();
            var caller = user.Identity?.Name ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "anonymous";

            var actor = services.GetRequiredService<CronlynActor>();
            actor.Name = caller;
            actor.Source = "mcp";

            var permission = RequiredPermission(tool);
            CallToolResult result;
            try
            {
                if (!await HasPermissionAsync(services, user, permission))
                {
                    throw CronlynMcpTools.Forbidden(tool, permission);
                }

                result = await next(request, cancellationToken);
            }
            catch (CronlynException e)
            {
                result = ErrorResult(e);
            }

            if (permission != McpPermissions.Read)
            {
                await AuditAsync(services, caller, tool, request.Params?.Arguments, result, cancellationToken);
            }

            return result;
        }

        private static string RequiredPermission(string tool) => tool switch
        {
            McpToolNames.ScheduleJob or McpToolNames.RetryJob or McpToolNames.PauseJob => McpPermissions.Write,
            McpToolNames.DeleteJob => McpPermissions.Delete,
            _ => McpPermissions.Read,
        };

        private static async Task<bool> HasPermissionAsync(IServiceProvider services, ClaimsPrincipal user, string permission)
        {
            var options = services.GetRequiredService<CronlynMcpOptions>();
            var policy = permission switch
            {
                McpPermissions.Read => null,
                McpPermissions.Write => options.WritePolicy ?? "",
                _ => options.DeletePolicy ?? "",
            };

            return policy switch
            {
                null => true,
                "" => false,
                _ => (await services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(user, policy)).Succeeded,
            };
        }

        private static CallToolResult ErrorResult(CronlynException e)
        {
            var error = new JsonObject
            {
                ["code"] = e.Code,
                ["message"] = e.Message,
                ["fix"] = e.Fix,
                ["helpLink"] = e.HelpLink,
            };
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = error.ToJsonString() }],
                StructuredContent = JsonSerializer.SerializeToElement(error, CronlynMcpTools.SerializerOptions),
            };
        }

        private static async Task AuditAsync(
            IServiceProvider services, string caller, string tool, IDictionary<string, JsonElement>? arguments, CallToolResult result, CancellationToken cancellationToken)
        {
            var target = arguments is null ? null
                : new[] { "jobId", "jobName", "name" }.Select(k => arguments.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                    .FirstOrDefault(v => v is not null);
            var resultJson = result.StructuredContent?.GetRawText()
                ?? string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));

            await services.GetRequiredService<IJobStorage>().AppendAuditAsync(new AuditEntry
            {
                Timestamp = services.GetRequiredService<TimeProvider>().GetUtcNow(),
                Actor = caller,
                Source = "mcp",
                Action = tool,
                Target = target,
                Arguments = arguments is null ? null : JsonSerializer.Serialize(arguments, CronlynMcpTools.SerializerOptions),
                Result = resultJson,
                Succeeded = result.IsError != true,
            }, cancellationToken);
        }
    }
}

namespace Microsoft.AspNetCore.Builder
{
    public static class CronlynMcpEndpointExtensions
    {
        /// <summary>Maps the MCP endpoint (Streamable HTTP), which always requires an authenticated caller.</summary>
        public static IEndpointConventionBuilder MapCronlynMcp(this IEndpointRouteBuilder endpoints, string pattern = "/cronlyn/mcp")
            => endpoints.MapMcp(pattern).RequireAuthorization(policy => policy.RequireAuthenticatedUser());
    }
}
