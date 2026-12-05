using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Mcp;
using Cronlyn.Remote;
using Microsoft.AspNetCore.Authentication;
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
        private const string Source = "mcp";

        /// <summary>
        /// Adds the MCP server's tools, with the permissions, exposed job types, approvals and change cap of <c>cronlyn.AddSecurity</c>, and
        /// the audit; map the endpoint with <c>app.MapCronlynMcp()</c>.
        /// </summary>
        public static CronlynBuilder AddMcp(this CronlynBuilder cronlyn)
        {
            ArgumentNullException.ThrowIfNull(cronlyn);
            cronlyn.Services.TryAddSingleton<McpRegistration>();
            cronlyn.Services.AddAuthorization();
            cronlyn.Services
                .AddMcpServer()
                .WithHttpTransport(http => http.Stateless = true)
                .WithTools<CronlynMcpTools>(CronlynMcpTools.SerializerOptions)
                .WithRequestFilters(filters => filters.AddCallToolFilter(next => (request, cancellationToken) =>
                    InvokeAsync(next, request, cancellationToken)));
            return cronlyn;
        }

        /// <summary>Every call goes through <see cref="RemoteGate"/>: actor, permission, rules, change cap, approvals and audit; Cronlyn errors become tool errors.</summary>
        private static async ValueTask<CallToolResult> InvokeAsync(
            McpRequestHandler<CallToolRequestParams, CallToolResult> next,
            RequestContext<CallToolRequestParams> request,
            CancellationToken cancellationToken)
        {
            var services = request.Services ?? throw new InvalidOperationException("The MCP request has no service provider.");
            var tool = request.Params?.Name ?? "";
            var user = request.User ?? new System.Security.Claims.ClaimsPrincipal();
            var caller = RemoteGate.CallerOf(user);

            var actor = services.GetRequiredService<CronlynActor>();
            actor.Name = caller;
            actor.Source = Source;
            actor.User = user;

            Dictionary<string, JsonElement> arguments = request.Params?.Arguments is { } given ? new(given, StringComparer.Ordinal) : [with(StringComparer.Ordinal)];
            var action = RemoteGate.ActionOf(tool, arguments);
            var refused = false;
            var reserved = 0;
            CallToolResult result;
            try
            {
                var authorization = services.GetRequiredService<CronlynAuthorization>();
                var permission = RemoteGate.PermissionOf(tool, action);
                if (!authorization.GetPermissions(user).HasFlag(permission))
                {
                    refused = true;
                    throw RemoteGate.Forbidden(tool, permission, authorization.IsConfigured);
                }

                RefuseUndeclaredArguments(request.MatchedPrimitive as McpServerTool, arguments);
                RefuseInvalidTags(arguments);

                if (await RemoteGate.TargetAsync(services, tool, arguments, cancellationToken) is { } target && !authorization.RulesAllow(user, action, target))
                {
                    refused = true;
                    throw RemoteGate.ForbiddenByRule(tool, target);
                }

                // A bulk call counts one change per job it may change (its limit), and gives back the ones it did not use.
                var changes = RemoteGate.ChangesOf(tool, arguments);
                if (action != CronlynAction.Read && authorization.MaxChangesPerMinute is { } limit && RemoteGate.Argument(arguments, "dryRun") is not { ValueKind: JsonValueKind.True })
                {
                    await RemoteGate.TakeChangesAsync(services, caller, limit, changes, cancellationToken);
                    reserved = changes;
                }

                // A call that carries an approval is checked against it even when its action is not held (a resume with the approval of a
                // pause, for example): an approval is good only for the call it approved.
                result = RemoteGate.NeedsApproval(authorization, action, arguments)
                         && await RemoteGate.RequireApprovalAsync(services, Source, caller, tool, arguments, cancellationToken) is { } approval
                    ? Pending(tool, RemoteGate.Target(arguments), approval.Id)
                    : await next(request, cancellationToken);

                if (reserved > 1)
                {
                    var used = result.IsError != true && result.StructuredContent is { } content && content.TryGetProperty("jobIds", out var ids) ? ids.GetArrayLength() : 0;
                    await RemoteGate.GiveBackChangesAsync(services, caller, reserved - used);
                }
            }
            catch (CronlynException e)
            {
                result = ErrorResult(e);
            }

            // Every call that changes something, and every refusal, read tools included.
            if (action != CronlynAction.Read || refused)
            {
                var resultJson = result.StructuredContent?.GetRawText() ?? string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
                await RemoteGate.AuditAsync(services, Source, caller, tool, arguments, resultJson, result.IsError != true, cancellationToken);
            }

            return result;
        }

        /// <summary>The answer of a call held for approval, in the tool's own result shape, so the structured content matches the tool's output schema.</summary>
        private static CallToolResult Pending(string tool, string? target, long approvalId)
        {
            object pending = tool switch
            {
                McpToolNames.ScheduleJob => new ScheduleJobResult(DryRun: false, Valid: true, [], JobId: null, [], approvalId),
                McpToolNames.BackfillJob => new BackfillJobResult(target ?? "", DryRun: false, [], Created: 0, approvalId),
                McpToolNames.RetryJobs or McpToolNames.CancelJobs => new BulkResult(DryRun: false, [], NextCursor: null, approvalId),
                McpToolNames.UpdateJob => new UpdateJobResult(target ?? "", DryRun: false, Valid: true, [], DueAt: null, approvalId),
                McpToolNames.TriggerJob => new TriggerJobResult(target ?? "", DryRun: false, Valid: true, [], JobId: null, approvalId),
                McpToolNames.CancelJob => new CancelJobResult(target ?? "", DryRun: false, Valid: true, [], Result: null, approvalId),
                _ => new ActionResult(target ?? "", DryRun: false, Valid: true, [], approvalId),
            };
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = $"Approval request {approvalId} was created; nothing changed. Once a user approves it, call {tool} again with the same arguments and approvalRequestId={approvalId}." }],
                StructuredContent = JsonSerializer.SerializeToElement(pending, pending.GetType(), CronlynMcpTools.SerializerOptions),
            };
        }

        /// <summary>
        /// Refuses a call with an argument the tool does not declare (compared without regard to case, as the SDK binds them): a typo such as
        /// <c>jobNmae</c> would otherwise be ignored and widen a filter to every job.
        /// </summary>
        private static void RefuseUndeclaredArguments(McpServerTool? tool, IReadOnlyDictionary<string, JsonElement> arguments)
        {
            if (tool is null || !tool.ProtocolTool.InputSchema.TryGetProperty("properties", out var properties))
            {
                return;
            }

            var declared = properties.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknown = arguments.Keys.Where(k => !declared.Contains(k)).ToList();
            if (unknown.Count > 0)
            {
                throw RemoteOperations.Invalid(
                    $"The tool '{tool.ProtocolTool.Name}' has no argument {string.Join(", ", unknown.Select(u => $"'{u}'"))}; it takes {string.Join(", ", declared)}.");
            }
        }

        /// <summary>Refuses a <c>tags</c> argument that is not an object of string pairs with <c>CRN-INVALID-REQUEST</c>, before the SDK binds it.</summary>
        private static void RefuseInvalidTags(IReadOnlyDictionary<string, JsonElement> arguments)
        {
            if (RemoteGate.Argument(arguments, "tags") is { } tags
                && tags.ValueKind != JsonValueKind.Null
                && (tags.ValueKind != JsonValueKind.Object || tags.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.String)))
            {
                throw RemoteOperations.Invalid("tags must be an object of string pairs, for example {\"order\": \"981\"}.");
            }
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
    }
}

namespace Cronlyn.Mcp
{
    /// <summary>Registered by <c>AddMcp</c>, so <c>MapCronlynMcp</c> can tell it was called.</summary>
    internal sealed class McpRegistration;
}

namespace Microsoft.AspNetCore.Builder
{
    /// <summary>Maps Cronlyn's MCP endpoint (<c>MapCronlynMcp</c>).</summary>
    public static class CronlynMcpEndpointExtensions
    {
        /// <summary>Maps the MCP endpoint (Streamable HTTP) at <paramref name="path"/>; it always requires an authenticated caller.</summary>
        /// <exception cref="InvalidOperationException">Cronlyn, or its MCP server (<c>cronlyn.AddMcp()</c>), is not registered.</exception>
        [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "Endpoint mapping is synchronous; the scheme provider answers from options without awaiting anything.")]
        public static IEndpointConventionBuilder MapCronlynMcp(this IEndpointRouteBuilder endpoints, string path = "/cronlyn/mcp")
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            Cronlyn.CronlynRegistration.EnsureRegistered(endpoints.ServiceProvider, nameof(MapCronlynMcp));
            if (endpoints.ServiceProvider.GetService<McpRegistration>() is null)
            {
                throw new InvalidOperationException("The Cronlyn MCP server is not registered: call cronlyn.AddMcp() in AddCronlyn.");
            }

            var group = endpoints.MapGroup(path);
            group.WithMetadata(new McpEndpointMetadata());
            group.MapMcp();

            // The server is stateless, so the SDK maps no GET (no server-initiated stream) and no DELETE (no session). The spec wants
            // 405 for them; without these endpoints another route on the path answers instead, such as the dashboard's pages under /cronlyn.
            group.MapMethods("", [HttpMethods.Get, HttpMethods.Delete], (HttpContext context) =>
            {
                context.Response.Headers.Allow = HttpMethods.Post;
                return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
            });

            // The app's default scheme, plus Cronlyn's API keys when configured. An explicit scheme list replaces the default one, so it is added back.
            var schemes = endpoints.ServiceProvider.GetService<Cronlyn.CronlynAuthorization>()?.RemoteSchemes ?? [];
            var defaultScheme = schemes.Count == 0 ? null
                : endpoints.ServiceProvider.GetRequiredService<IAuthenticationSchemeProvider>().GetDefaultAuthenticateSchemeAsync().GetAwaiter().GetResult()?.Name;
            return group.RequireAuthorization(policy => policy
                .AddAuthenticationSchemes([.. schemes, .. defaultScheme is null || schemes.Contains(defaultScheme) ? [] : new[] { defaultScheme }])
                .RequireAuthenticatedUser());
        }
    }
}
