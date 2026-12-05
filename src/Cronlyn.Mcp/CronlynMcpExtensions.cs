using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Engine;
using Cronlyn.Mcp;
using Cronlyn.Storage;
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
        /// <summary>
        /// Adds the MCP server's tools, with the permissions, exposed job types, approvals and change cap of <c>cronlyn.AddSecurity</c>, and
        /// the audit; map the endpoint with <c>app.MapCronlynMcp()</c>.
        /// </summary>
        public static CronlynBuilder AddMcp(this CronlynBuilder cronlyn)
        {
            ArgumentNullException.ThrowIfNull(cronlyn);
            cronlyn.Services.TryAddSingleton<McpRegistration>();
            cronlyn.Services.TryAddScoped(ApprovalService.Create);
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
            actor.User = user;

            var arguments = request.Params?.Arguments;
            var action = ActionOf(tool, arguments);
            var refused = false;
            var reserved = 0;
            CallToolResult result;
            try
            {
                var authorization = services.GetRequiredService<CronlynAuthorization>();
                var permission = CronlynAuthorization.RequiredPermission(action);
                if (!authorization.GetPermissions(user).HasFlag(permission))
                {
                    refused = true;
                    throw CronlynMcpTools.Forbidden(tool, permission, authorization.IsConfigured);
                }

                RefuseUndeclaredArguments(request.MatchedPrimitive as McpServerTool, arguments);
                RefuseInvalidTags(arguments);

                if (await TargetAsync(services, tool, arguments, cancellationToken) is { } target && !authorization.RulesAllow(user, action, target))
                {
                    refused = true;
                    throw CronlynMcpTools.ForbiddenByRule(tool, target);
                }

                // retry_jobs counts one change per job it may replay (its limit), and gives back the ones it did not use.
                var changes = tool == McpToolNames.RetryJobs ? BulkLimit(arguments) : 1;
                if (action != CronlynAction.Read && authorization.MaxChangesPerMinute is { } limit && Argument(arguments, "dryRun") is not { ValueKind: JsonValueKind.True })
                {
                    await TakeChangeAsync(services, caller, limit, changes, cancellationToken);
                    reserved = changes;
                }

                // A call that carries an approval is checked against it even when its action is not held (a resume with the approval of a
                // pause, for example): an approval is good only for the call it approved.
                result = action != CronlynAction.Read && (authorization.ApprovalActions.Contains(action) || Argument(arguments, "approvalRequestId") is { ValueKind: JsonValueKind.Number })
                    ? await RequireApprovalAsync(services, caller, tool, request.Params?.Arguments, cancellationToken) ?? await next(request, cancellationToken)
                    : await next(request, cancellationToken);

                if (reserved > 1)
                {
                    var used = result.IsError != true && result.StructuredContent is { } content && content.TryGetProperty("jobIds", out var ids) ? ids.GetArrayLength() : 0;
                    await GiveBackChangesAsync(services, caller, reserved - used);
                }
            }
            catch (CronlynException e)
            {
                result = ErrorResult(e);
            }

            // Every call that changes something, and every refusal, read tools included.
            if (action != CronlynAction.Read || refused)
            {
                await AuditAsync(services, caller, tool, arguments, result, cancellationToken);
            }

            return result;
        }

        /// <summary>
        /// Refuses a call with an argument the tool does not declare (compared without regard to case, as the SDK binds them): a typo such as
        /// <c>jobNmae</c> would otherwise be ignored and widen a filter to every job.
        /// </summary>
        private static void RefuseUndeclaredArguments(McpServerTool? tool, IDictionary<string, JsonElement>? arguments)
        {
            if (tool is null || arguments is null || !tool.ProtocolTool.InputSchema.TryGetProperty("properties", out var properties))
            {
                return;
            }

            var declared = properties.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknown = arguments.Keys.Where(k => !declared.Contains(k)).ToList();
            if (unknown.Count > 0)
            {
                throw CronlynMcpTools.Invalid(
                    $"The tool '{tool.ProtocolTool.Name}' has no argument {string.Join(", ", unknown.Select(u => $"'{u}'"))}; it takes {string.Join(", ", declared)}.");
            }
        }

        /// <summary>Refuses a <c>tags</c> argument that is not an object of string pairs with <c>CRN-INVALID-REQUEST</c>, before the SDK binds it.</summary>
        private static void RefuseInvalidTags(IDictionary<string, JsonElement>? arguments)
        {
            if (Argument(arguments, "tags") is { } tags
                && tags.ValueKind != JsonValueKind.Null
                && (tags.ValueKind != JsonValueKind.Object || tags.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.String)))
            {
                throw CronlynMcpTools.Invalid("tags must be an object of string pairs, for example {\"order\": \"981\"}.");
            }
        }

        /// <summary>Counts one change of the caller in the current minute, or refuses the call when the caller already made <paramref name="limit"/>.</summary>
        private static async Task TakeChangeAsync(IServiceProvider services, string caller, int limit, int changes, CancellationToken cancellationToken)
        {
            var storage = services.GetRequiredService<IJobStorage>();
            var minute = RateLimiter.WindowStart(services.GetRequiredService<TimeProvider>().GetUtcNow(), OneMinute);
            var counter = RateLimiter.Counter("mcp", caller, minute);
            if (await RateLimiter.AddAsync(storage, counter, changes, minute, OneMinute, cancellationToken) <= limit)
            {
                return;
            }

            await RateLimiter.AddAsync(storage, counter, -changes, minute, OneMinute, CancellationToken.None);
            throw new CronlynException(
                CronlynErrorCodes.RateLimited,
                changes == 1
                    ? $"'{caller}' made {limit} changes this minute, the limit (MaxChangesPerMinute); call again from {minute + OneMinute:O}."
                    : $"This call may make {changes} changes, more than '{caller}' has left this minute under the limit of {limit} (MaxChangesPerMinute).",
                changes == 1
                    ? "Wait for the next minute, or raise MaxChangesPerMinute in cronlyn.AddSecurity(...)."
                    : "Pass a lower limit, wait for the next minute, or raise MaxChangesPerMinute in cronlyn.AddSecurity(...).");
        }

        /// <summary>Gives back changes a call reserved and did not make (a bulk call that replayed fewer jobs than its limit).</summary>
        private static async Task GiveBackChangesAsync(IServiceProvider services, string caller, int changes)
        {
            if (changes > 0)
            {
                var minute = RateLimiter.WindowStart(services.GetRequiredService<TimeProvider>().GetUtcNow(), OneMinute);
                await RateLimiter.AddAsync(services.GetRequiredService<IJobStorage>(), RateLimiter.Counter("mcp", caller, minute), -changes, minute, OneMinute, CancellationToken.None);
            }
        }

        /// <summary>How many jobs a <c>retry_jobs</c> call may replay: its <c>limit</c>, 1 to 50, 50 by default.</summary>
        private static int BulkLimit(IDictionary<string, JsonElement>? arguments)
            => Argument(arguments, "limit") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var limit) ? Math.Clamp(limit, 1, 50) : 50;

        private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

        private static CronlynAction ActionOf(string tool, IDictionary<string, JsonElement>? arguments) => tool switch
        {
            McpToolNames.ScheduleJob => CronlynAction.Schedule,
            McpToolNames.RetryJob or McpToolNames.RetryJobs => CronlynAction.Retry,
            McpToolNames.BackfillJob => CronlynAction.Trigger,
            McpToolNames.PauseJob or McpToolNames.PauseQueue => Argument(arguments, "resume") is { ValueKind: JsonValueKind.True }
                ? CronlynAction.Resume
                : CronlynAction.Pause,
            McpToolNames.DeleteJob => CronlynAction.Delete,
            _ => CronlynAction.Read,
        };

        /// <summary>
        /// The job a call names, for the <c>Authorize</c> rules: <c>jobId</c> (an execution), <c>jobName</c> (a job type), <c>name</c> (a recurring job)
        /// or <c>queue</c> (every job of a queue, named <c>*</c>).
        /// Null for the tools that work on many jobs (they filter each one) and for a job id that does not exist (the tool reports it).
        /// </summary>
        private static async Task<JobTarget?> TargetAsync(
            IServiceProvider services, string tool, IDictionary<string, JsonElement>? arguments, CancellationToken cancellationToken)
        {
            if (tool is McpToolNames.ListJobs or McpToolNames.RetryJobs or McpToolNames.ListApprovals)
            {
                return null;
            }

            if (tool is McpToolNames.PauseQueue)
            {
                return String(arguments, "queue") is { } queue ? new JobTarget(JobTargets.AnyJob, queue) : null;
            }

            var storage = services.GetRequiredService<IJobStorage>();
            if (String(arguments, "jobId") is { } jobId)
            {
                return JobId.TryParse(jobId, out var id) && await storage.GetJobAsync(id, cancellationToken) is { } job ? JobTargets.Of(job) : null;
            }

            return (String(arguments, "jobName") ?? String(arguments, "name")) is { } name
                ? await JobTargets.OfNameAsync(name, storage, services.GetRequiredService<JobRegistry>(), cancellationToken)
                : null;
        }

        private static string? String(IDictionary<string, JsonElement>? arguments, string key)
            => Argument(arguments, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

        private static string? Target(IDictionary<string, JsonElement>? arguments)
            => TargetArguments.Select(k => String(arguments, k)).FirstOrDefault(v => v is not null);

        private static readonly string[] TargetArguments = ["jobId", "jobName", "name", "queue"];

        /// <summary>
        /// A call to a tool that requires approval: without <c>approvalRequestId</c>, creates an approval request for the call's exact
        /// arguments and returns its id (null: none created, the call goes on). With the id of an unused request this caller asked for, approved
        /// for the same tool and the same arguments, the call goes on; any other id is refused with <see cref="CronlynErrorCodes.ApprovalInvalid"/>.
        /// </summary>
        private static async Task<CallToolResult?> RequireApprovalAsync(
            IServiceProvider services, string caller, string tool, IDictionary<string, JsonElement>? arguments, CancellationToken cancellationToken)
        {
            if (Argument(arguments, "dryRun") is { ValueKind: JsonValueKind.True })
            {
                return null;
            }

            var target = Target(arguments);
            var canonical = CanonicalArguments(arguments);
            var approvals = services.GetRequiredService<ApprovalService>();
            if (Argument(arguments, "approvalRequestId") is { ValueKind: JsonValueKind.Number } idArgument && idArgument.TryGetInt64(out var id))
            {
                // An approval is good for one call, by the caller that asked for it, with the arguments it was asked for: the redemption
                // counter is atomic across nodes.
                var approved = await approvals.GetAsync(id, cancellationToken);
                if (approved is { Source: "mcp", State: ApprovalState.Approved } && approved.Action == tool && approved.Arguments == canonical && approved.RequestedBy == caller
                    && await services.GetRequiredService<IJobStorage>().IncrementCounterAsync(
                        $"cronlyn:approvals:{id}:redeemed", 1, DateTimeOffset.MaxValue, cancellationToken) == 1)
                {
                    return null;
                }

                throw new CronlynException(
                    CronlynErrorCodes.ApprovalInvalid,
                    $"Approval request {id} is not an unused approved request of this caller for {tool} with these arguments (state: {approved?.State.ToString() ?? "not found"}); nothing changed.",
                    $"Call {tool} again without approvalRequestId to ask for a new approval, then repeat the same call with the new id once a user approves it.");
            }

            var approval = await approvals.RequestAsync(new NewApprovalRequest
            {
                Source = "mcp",
                RequestedBy = caller,
                Action = tool,
                Target = target,
                Arguments = canonical,
            }, cancellationToken);
            // The tool's own result shape, so the structured content matches the tool's output schema.
            object pending = tool switch
            {
                McpToolNames.ScheduleJob => new ScheduleJobResult(DryRun: false, Valid: true, [], JobId: null, [], approval.Id),
                McpToolNames.BackfillJob => new BackfillJobResult(target ?? "", DryRun: false, [], Created: 0, approval.Id),
                McpToolNames.RetryJobs => new BulkRetryResult(DryRun: false, [], NextCursor: null, approval.Id),
                _ => new ActionResult(target ?? "", DryRun: false, Valid: true, [], approval.Id),
            };
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = $"Approval request {approval.Id} was created; nothing changed. Once a user approves it, call {tool} again with the same arguments and approvalRequestId={approval.Id}." }],
                StructuredContent = JsonSerializer.SerializeToElement(pending, pending.GetType(), CronlynMcpTools.SerializerOptions),
            };
        }

        /// <summary>
        /// The arguments an approval is bound to: names in lower case (the SDK binds them without regard to case), sorted, without
        /// <c>approvalRequestId</c> and <c>dryRun</c>; values as the caller sent them.
        /// </summary>
        internal static string CanonicalArguments(IDictionary<string, JsonElement>? arguments)
        {
            var bound = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (name, value) in arguments ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal))
            {
                var key = name.ToLowerInvariant();
                if (key is not ("approvalrequestid" or "dryrun") && !bound.TryAdd(key, value))
                {
                    throw new CronlynException(
                        CronlynErrorCodes.ApprovalInvalid,
                        $"The argument '{name}' is given twice, in different cases; nothing changed.",
                        "Give each argument once.");
                }
            }

            return JsonSerializer.Serialize(bound, CronlynMcpTools.SerializerOptions);
        }

        /// <summary>An argument by name, whatever its case (the SDK binds names that way).</summary>
        private static JsonElement? Argument(IDictionary<string, JsonElement>? arguments, string name)
            => arguments?.FirstOrDefault(a => string.Equals(a.Key, name, StringComparison.OrdinalIgnoreCase)) is { Key: not null } found ? found.Value : null;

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
            var schemes = endpoints.ServiceProvider.GetService<Cronlyn.CronlynAuthorization>()?.McpSchemes ?? [];
            var defaultScheme = schemes.Count == 0 ? null
                : endpoints.ServiceProvider.GetRequiredService<IAuthenticationSchemeProvider>().GetDefaultAuthenticateSchemeAsync().GetAwaiter().GetResult()?.Name;
            return group.RequireAuthorization(policy => policy
                .AddAuthenticationSchemes([.. schemes, .. defaultScheme is null || schemes.Contains(defaultScheme) ? [] : new[] { defaultScheme }])
                .RequireAuthenticatedUser());
        }
    }
}
