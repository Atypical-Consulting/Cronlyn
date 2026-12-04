using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Mcp;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cronlyn
{
    /// <summary>Registers Cronlyn's MCP server (<c>AddMcp</c>).</summary>
    public static class CronlynMcpExtensions
    {
        /// <summary>Adds the MCP server's tools, permissions and audit.</summary>
        public static CronlynBuilder AddMcp(this CronlynBuilder cronlyn, Action<CronlynMcpOptions>? configure = null)
        {
            var options = new CronlynMcpOptions();
            configure?.Invoke(options);
            cronlyn.Services.AddSingleton(options);
            cronlyn.Services.TryAddScoped<ApprovalService>();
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

                var options = services.GetRequiredService<CronlynMcpOptions>();
                result = options.ApprovalRequiredTools.Contains(tool)
                    ? await RequireApprovalAsync(services, options, caller, tool, request.Params?.Arguments, cancellationToken) ?? await next(request, cancellationToken)
                    : await next(request, cancellationToken);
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
            McpToolNames.ScheduleJob or McpToolNames.RetryJob or McpToolNames.RetryJobs or McpToolNames.PauseJob => McpPermissions.Write,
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

        private static string? Target(IDictionary<string, JsonElement>? arguments) => arguments is null ? null
            : new[] { "jobId", "jobName", "name" }.Select(k => arguments.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                .FirstOrDefault(v => v is not null);

        /// <summary>
        /// A call to a tool that requires approval: without <c>approvalRequestId</c>, creates an approval request and returns its id (null: none
        /// created, the call goes on). With the id of a request approved for the same tool and target, the call goes on.
        /// </summary>
        private static async Task<CallToolResult?> RequireApprovalAsync(
            IServiceProvider services, CronlynMcpOptions options, string caller, string tool, IDictionary<string, JsonElement>? arguments, CancellationToken cancellationToken)
        {
            if (arguments is not null && arguments.TryGetValue("dryRun", out var dryRun) && dryRun.ValueKind == JsonValueKind.True)
            {
                return null;
            }

            var target = Target(arguments);
            var approvals = services.GetRequiredService<ApprovalService>();
            if (arguments is not null && arguments.TryGetValue("approvalRequestId", out var idArgument) && idArgument.ValueKind == JsonValueKind.Number
                && idArgument.TryGetInt64(out var id))
            {
                var approved = await approvals.GetAsync(id, cancellationToken);
                return approved is { Source: "mcp", State: ApprovalState.Approved } && approved.Action == tool && approved.Target == target
                    ? null
                    : new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = $"Approval request {id} is not an approved request for {tool} on '{target}' (state: {approved?.State.ToString() ?? "not found"})." }],
                    };
            }

            var approval = await approvals.RequestAsync(new NewApprovalRequest
            {
                Source = "mcp",
                RequestedBy = caller,
                Action = tool,
                Target = target,
                ApproverRole = options.ApproverRole,
            }, cancellationToken);
            var pending = new ActionResult(target ?? "", DryRun: false, Valid: true, [], approval.Id);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = $"Approval request {approval.Id} was created; nothing changed. Once a user approves it, call {tool} again with approvalRequestId={approval.Id}." }],
                StructuredContent = JsonSerializer.SerializeToElement(pending, CronlynMcpTools.SerializerOptions),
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
            var target = Target(arguments);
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
    /// <summary>Maps Cronlyn's MCP endpoint (<c>MapCronlynMcp</c>).</summary>
    public static class CronlynMcpEndpointExtensions
    {
        /// <summary>Maps the MCP endpoint (Streamable HTTP), which always requires an authenticated caller.</summary>
        public static IEndpointConventionBuilder MapCronlynMcp(this IEndpointRouteBuilder endpoints, string pattern = "/cronlyn/mcp")
        {
            var group = endpoints.MapGroup(pattern);
            group.MapMcp();

            // The server is stateless, so the SDK maps no GET (no server-initiated stream) and no DELETE (no session). The spec wants
            // 405 for them; without these endpoints another route on the path answers instead, such as the dashboard's pages under /cronlyn.
            group.MapMethods("", [HttpMethods.Get, HttpMethods.Delete], (HttpContext context) =>
            {
                context.Response.Headers.Allow = HttpMethods.Post;
                return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
            });

            return group.RequireAuthorization(policy => policy.RequireAuthenticatedUser());
        }
    }
}
