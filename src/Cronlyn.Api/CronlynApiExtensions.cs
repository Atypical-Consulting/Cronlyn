using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Cronlyn.Api;
using Cronlyn.Remote;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn
{
    /// <summary>Registers Cronlyn's HTTP API (<c>AddApi</c>).</summary>
    public static class CronlynApiExtensions
    {
        /// <summary>
        /// Adds the HTTP API, with the permissions, exposed job types, approvals and change cap of <c>cronlyn.AddSecurity</c>, and the audit;
        /// map the routes with <c>app.MapCronlynApi()</c>.
        /// </summary>
        public static CronlynBuilder AddApi(this CronlynBuilder cronlyn)
        {
            ArgumentNullException.ThrowIfNull(cronlyn);
            cronlyn.Services.TryAddSingleton<ApiRegistration>();
            cronlyn.Services.TryAddSingleton<JobChangeReader>();
            cronlyn.Services.AddAuthorization();
            return cronlyn;
        }
    }
}

namespace Cronlyn.Api
{
    /// <summary>Registered by <c>AddApi</c>, so <c>MapCronlynApi</c> can tell it was called.</summary>
    internal sealed class ApiRegistration;

    /// <summary>What the endpoints of <c>MapCronlynMcp</c> and <c>MapCronlynApi</c> share: they take an API key, and always need an authenticated caller.</summary>
    internal static class RemoteEndpoints
    {
        /// <summary>Requires an authenticated caller on <paramref name="group"/>: the app's default scheme, plus Cronlyn's API keys when configured.</summary>
        [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "Endpoint mapping is synchronous; the scheme provider answers from options without awaiting anything.")]
        public static RouteGroupBuilder RequireCaller(RouteGroupBuilder group, IServiceProvider services)
        {
            group.WithMetadata(new RemoteEndpointMetadata());

            // An explicit scheme list replaces the default one, so it is added back.
            var schemes = services.GetService<CronlynAuthorization>()?.RemoteSchemes ?? [];
            var defaultScheme = schemes.Count == 0 ? null
                : services.GetRequiredService<IAuthenticationSchemeProvider>().GetDefaultAuthenticateSchemeAsync().GetAwaiter().GetResult()?.Name;
            group.RequireAuthorization(policy => policy
                .AddAuthenticationSchemes([.. schemes, .. defaultScheme is null || schemes.Contains(defaultScheme) ? [] : new[] { defaultScheme }])
                .RequireAuthenticatedUser());
            return group;
        }
    }

    /// <summary>
    /// Every call of the HTTP API: reads the arguments (a JSON body for a change, the query string otherwise, and the route), refuses an unknown
    /// one, then goes through <see cref="RemoteGate"/> (permission, rules, change cap, approvals, audit) as an MCP call does, with the source <c>api</c>.
    /// </summary>
    internal static class ApiPipeline
    {
        private const string Source = "api";

        public static async Task HandleAsync(HttpContext http, ApiRoute route)
        {
            var services = http.RequestServices;
            var cancellationToken = http.RequestAborted;
            var user = http.User;
            var caller = RemoteGate.CallerOf(user);
            var actor = services.GetRequiredService<CronlynActor>();
            actor.Name = caller;
            actor.Source = Source;
            actor.User = user;

            var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var action = route.Method == "GET" ? CronlynAction.Read : CronlynAction.Update; // until the arguments are read
            var refused = false;
            string? audited = null;
            try
            {
                if (route.HasBody && !http.Request.HasJsonContentType())
                {
                    refused = true;
                    await WriteProblemAsync(http, StatusCodes.Status415UnsupportedMediaType, new CronlynException(
                        CronlynErrorCodes.InvalidRequest,
                        $"{route.OperationId} takes a JSON body, sent with Content-Type: application/json; this request sent '{http.Request.ContentType}'.",
                        "Send the arguments as a JSON object with Content-Type: application/json, {} when there are none."));
                    audited = "415";
                    return;
                }

                await ReadArgumentsAsync(http, route, arguments, cancellationToken);
                action = await RemoteGate.ActionOfAsync(services, route.OperationId, arguments, cancellationToken);

                var authorization = services.GetRequiredService<CronlynAuthorization>();
                var permission = RemoteGate.PermissionOf(route.OperationId, action);
                if (!authorization.GetPermissions(user).HasFlag(permission))
                {
                    refused = true;
                    throw RemoteGate.Forbidden(route.OperationId, permission, authorization.IsConfigured);
                }

                if (await RemoteGate.TargetAsync(services, route.OperationId, arguments, cancellationToken) is { } target && !authorization.RulesAllow(user, action, target))
                {
                    refused = true;
                    throw RemoteGate.ForbiddenByRule(route.OperationId, target);
                }

                var reserved = 0;
                var dryRun = RemoteGate.Argument(arguments, "dryRun") is { ValueKind: JsonValueKind.True };
                if (action != CronlynAction.Read && authorization.MaxChangesPerMinute is { } limit && !dryRun)
                {
                    reserved = RemoteGate.ChangesOf(route.OperationId, arguments);
                    await RemoteGate.TakeChangesAsync(services, caller, limit, reserved, cancellationToken);
                }

                if (RemoteGate.NeedsApproval(authorization, action, arguments)
                    && await RemoteGate.RequireApprovalAsync(services, Source, caller, route.OperationId, arguments, cancellationToken) is { } approval)
                {
                    await RemoteGate.GiveBackChangesAsync(services, caller, reserved);
                    var held = new ApprovalRequired(
                        approval.Id,
                        $"Approval request {approval.Id} was created; nothing changed. Once a user approves it, send the same request again with approvalRequestId={approval.Id}.");
                    audited = JsonSerializer.Serialize(held, RemoteJson.Default.ApprovalRequired);
                    http.Response.StatusCode = StatusCodes.Status202Accepted;
                    await http.Response.WriteAsJsonAsync(held, RemoteJson.Default.ApprovalRequired, cancellationToken: cancellationToken);
                    return;
                }

                if (route.StreamAsync is { } stream)
                {
                    await stream(http, new ApiCall(services.GetRequiredService<RemoteOperations>(), arguments));
                    return;
                }

                var result = await route.RunAsync(new ApiCall(services.GetRequiredService<RemoteOperations>(), arguments), cancellationToken);
                if (reserved > 1 && result.Value is BulkResult bulk)
                {
                    await RemoteGate.GiveBackChangesAsync(services, caller, reserved - bulk.JobIds.Count);
                }

                audited = action == CronlynAction.Read ? null : JsonSerializer.Serialize(result.Value, result.TypeInfo);
                http.Response.StatusCode = result.Status;
                http.Response.ContentType = "application/json; charset=utf-8";
                await JsonSerializer.SerializeAsync(http.Response.Body, result.Value, result.TypeInfo, cancellationToken);
            }
            catch (CronlynException e)
            {
                audited = $$"""{"code":"{{e.Code}}","message":{{JsonSerializer.Serialize(e.Message, RemoteJson.Default.String)}}}""";
                if (e.Code == CronlynErrorCodes.RateLimited)
                {
                    http.Response.Headers.RetryAfter = Math.Ceiling(RemoteGate.UntilNextMinute(services).TotalSeconds).ToString(CultureInfo.InvariantCulture);
                }

                await WriteProblemAsync(http, StatusOf(e.Code), e);
            }
            finally
            {
                // Every change and every refusal, read routes included.
                if (action != CronlynAction.Read || refused)
                {
                    await RemoteGate.AuditAsync(services, Source, caller, route.OperationId, arguments, audited, succeeded: !refused && http.Response.StatusCode < 300, CancellationToken.None);
                }
            }
        }

        /// <summary>The route's value, then the body (a change) or the query string, refusing any argument the route does not declare.</summary>
        private static async Task ReadArgumentsAsync(HttpContext http, ApiRoute route, Dictionary<string, JsonElement> arguments, CancellationToken cancellationToken)
        {
            var declared = route.Arguments.ToDictionary(a => a.Name, a => a.Type, StringComparer.Ordinal);
            var unknown = new List<string>();
            if (route.HasBody)
            {
                JsonElement body;
                try
                {
                    body = http.Request.ContentLength == 0 ? JsonElement.Parse("{}") : await JsonSerializer.DeserializeAsync(http.Request.Body, RemoteJson.Default.JsonElement, cancellationToken);
                }
                catch (JsonException e)
                {
                    throw RemoteOperations.Invalid($"The body is not valid JSON: {e.Message}");
                }

                if (body.ValueKind != JsonValueKind.Object)
                {
                    throw RemoteOperations.Invalid("The body must be a JSON object, {} when there are no arguments.");
                }

                foreach (var member in body.EnumerateObject())
                {
                    if (declared.ContainsKey(member.Name))
                    {
                        arguments[member.Name] = member.Value.Clone();
                    }
                    else
                    {
                        unknown.Add(member.Name);
                    }
                }
            }
            else
            {
                foreach (var (name, values) in http.Request.Query)
                {
                    if (name == TagParameter && declared.GetValueOrDefault("tags") == ArgumentType.Tags)
                    {
                        arguments["tags"] = TagsFromQuery(values);
                    }
                    else if (declared.TryGetValue(name, out var type) && type != ArgumentType.Tags)
                    {
                        arguments[name] = FromQuery(name, values.ToString(), type);
                    }
                    else
                    {
                        unknown.Add(name);
                    }
                }
            }

            if (unknown.Count > 0)
            {
                var names = declared.Select(d => d.Value == ArgumentType.Tags && !route.HasBody ? TagParameter : d.Key);
                throw RemoteOperations.Invalid(
                    $"{route.OperationId} has no argument {string.Join(", ", unknown.Select(u => $"'{u}'"))}; it takes {(declared.Count == 0 ? "none" : string.Join(", ", names))}.");
            }

            if (route.RouteArgument is { } argument && http.Request.RouteValues.TryGetValue(route.Path.Contains("{id}", StringComparison.Ordinal) ? "id" : "name", out var value) && value is string text)
            {
                arguments[argument] = argument == "id" && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    ? JsonSerializer.SerializeToElement(id, RemoteJson.Default.Int64)
                    : JsonSerializer.SerializeToElement(text, RemoteJson.Default.String);
            }
        }

        /// <summary>The query parameter of a tag filter, repeatable: <c>?tag=order:981&amp;tag=region:eu</c>.</summary>
        internal const string TagParameter = "tag";

        /// <summary>The <c>tag=key:value</c> parameters as the <c>tags</c> object a body carries.</summary>
        private static JsonElement TagsFromQuery(Microsoft.Extensions.Primitives.StringValues values)
        {
            var tags = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var value in values)
            {
                var colon = value?.IndexOf(':', StringComparison.Ordinal) ?? -1;
                if (colon <= 0 || !tags.TryAdd(value![..colon], value[(colon + 1)..]))
                {
                    throw RemoteOperations.Invalid($"'{TagParameter}' must be key:value, once per key, for example ?tag=order:981; got '{value}'.");
                }
            }

            return JsonSerializer.SerializeToElement(tags, RemoteJson.Default.SortedDictionaryStringString);
        }

        private static JsonElement FromQuery(string name, string text, ArgumentType type) => type switch
        {
            ArgumentType.Integer => long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                ? JsonSerializer.SerializeToElement(number, RemoteJson.Default.Int64)
                : throw RemoteOperations.Invalid($"'{name}' must be an integer."),
            ArgumentType.Boolean => bool.TryParse(text, out var flag)
                ? JsonSerializer.SerializeToElement(flag, RemoteJson.Default.Boolean)
                : throw RemoteOperations.Invalid($"'{name}' must be true or false."),
            _ => JsonSerializer.SerializeToElement(text, RemoteJson.Default.String),
        };

        /// <summary>The HTTP status of a Cronlyn error code.</summary>
        internal static int StatusOf(string code) => code switch
        {
            CronlynErrorCodes.InvalidRequest or CronlynErrorCodes.BackfillRange or CronlynErrorCodes.ScheduleInvalid => StatusCodes.Status400BadRequest,
            CronlynErrorCodes.Forbidden or CronlynErrorCodes.JobNotExposed or CronlynErrorCodes.ApprovalForbidden => StatusCodes.Status403Forbidden,
            CronlynErrorCodes.NotFound => StatusCodes.Status404NotFound,
            CronlynErrorCodes.JobState or CronlynErrorCodes.ApprovalInvalid or CronlynErrorCodes.RecurringConflict or CronlynErrorCodes.RecurringDeclared
                => StatusCodes.Status409Conflict,
            CronlynErrorCodes.RateLimited => StatusCodes.Status429TooManyRequests,
            _ => StatusCodes.Status422UnprocessableEntity,
        };

        internal static Task WriteProblemAsync(HttpContext http, int status, CronlynException e)
        {
            http.Response.StatusCode = status;
            var problem = new CronlynProblem(
                e.HelpLink ?? $"https://cronlyn.dev/errors/{e.Code}", ReasonPhrases.GetReasonPhrase(status), status, e.Message, e.Code, e.Fix, http.Request.PathBase + http.Request.Path);
            return http.Response.WriteAsJsonAsync(problem, RemoteJson.Default.CronlynProblem, "application/problem+json", http.RequestAborted);
        }
    }
}

namespace Cronlyn.Api
{
    /// <summary>
    /// Every call of a webhook (<c>MapCronlynWebhooks</c>): finds the webhook by name (404), reads the body up to its limit (413), runs its verifier
    /// (401, or 403 for an API key), maps or deserializes the payload (400, or 200 ignored), then enqueues the job with the delivery id as its
    /// idempotency key and answers 202 with its id. Each enqueue is audited with the source <c>webhook</c>.
    /// </summary>
    internal static class WebhookPipeline
    {
        private const string Source = "webhook";

        public static async Task HandleAsync(HttpContext http, IReadOnlyDictionary<string, JobDefinition> hooks)
        {
            var services = http.RequestServices;
            var cancellationToken = http.RequestAborted;
            var name = http.Request.RouteValues["name"] as string ?? "";
            if (!hooks.TryGetValue(name, out var job))
            {
                await ApiPipeline.WriteProblemAsync(http, StatusCodes.Status404NotFound, new CronlynException(
                    CronlynErrorCodes.NotFound,
                    $"No webhook is named '{name}'.",
                    $"Check the sender's URL, or declare the webhook with job.RunOnWebhook(\"{name}\", ...)."));
                return;
            }

            var hook = job.Options.Webhook!;
            if (await ReadBodyAsync(http.Request, hook.MaxBodySize, cancellationToken) is not { } body)
            {
                await ApiPipeline.WriteProblemAsync(http, StatusCodes.Status413PayloadTooLarge, new CronlynException(
                    CronlynErrorCodes.WebhookTooLarge,
                    $"The body of the webhook '{name}' is over {hook.MaxBodySize} bytes.",
                    "Raise hook.MaxBodySize in job.RunOnWebhook if the sender's bodies are this large."));
                return;
            }

            var headers = http.Request.Headers;
            var query = http.Request.Query;
            var request = new WebhookRequest(body, h => headers.TryGetValue(h, out var v) ? v.ToString() : null, q => query.TryGetValue(q, out var v) ? v.ToString() : null);
            var caller = $"webhook:{name}";
            var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["jobName"] = JsonSerializer.SerializeToElement(job.Name, RemoteJson.Default.String),
            };

            try
            {
                if (hook.RequiresApiKey)
                {
                    var user = await AuthenticateAsync(http, name);
                    caller = RemoteGate.CallerOf(user);
                    if (await RefusalAsync(services, user, job, cancellationToken) is { } refusal)
                    {
                        await RemoteGate.AuditAsync(services, Source, caller, OperationIds.ScheduleJob, arguments, $$"""{"code":"{{refusal.Code}}"}""", succeeded: false, CancellationToken.None);
                        throw refusal;
                    }
                }
                else if (hook.Check!(request, services.GetRequiredService<TimeProvider>().GetUtcNow()) is { } reason)
                {
                    // Says what was wrong, never the expected signature.
                    throw new CronlynException(
                        CronlynErrorCodes.WebhookSignature,
                        $"The webhook '{name}' was refused: {reason}",
                        "Check that the sender signs with the secret configured for this webhook, and that nothing between them changes the body.");
                }

                JsonElement payload;
                try
                {
                    if (hook.Map is not { } map)
                    {
                        payload = JsonElement.Parse(body);
                    }
                    else if (map(request) is { } mapped)
                    {
                        payload = JsonElement.Parse(job.SerializePayload(mapped) ?? "null");
                    }
                    else
                    {
                        http.Response.ContentType = "application/json; charset=utf-8";
                        await http.Response.WriteAsync("""{"ignored":true}""", cancellationToken);
                        return;
                    }
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException)
                {
                    throw Unfit(name, job, e);
                }

                var actor = services.GetRequiredService<CronlynActor>();
                actor.Name = caller;
                actor.Source = Source;
                var deliveryId = hook.DeliveryId is { } header && headers.TryGetValue(header, out var value) && !string.IsNullOrEmpty(value) ? value.ToString() : null;
                JobId id;
                try
                {
                    id = await services.GetRequiredService<IJobScheduler>().EnqueueAsync(job.Name, payload, new EnqueueOptions { IdempotencyKey = deliveryId }, cancellationToken);
                }
                catch (JsonException e)
                {
                    throw Unfit(name, job, e); // the body is JSON, but not the job's payload type
                }

                var answer = $$"""{"jobId":"{{id}}"}""";
                await RemoteGate.AuditAsync(services, Source, caller, OperationIds.ScheduleJob, arguments, answer, succeeded: true, CancellationToken.None);
                http.Response.StatusCode = StatusCodes.Status202Accepted;
                http.Response.ContentType = "application/json; charset=utf-8";
                await http.Response.WriteAsync(answer, cancellationToken);
            }
            catch (CronlynException e)
            {
                await ApiPipeline.WriteProblemAsync(http, e.Code == CronlynErrorCodes.WebhookSignature ? StatusCodes.Status401Unauthorized : ApiPipeline.StatusOf(e.Code), e);
            }
        }

        private static CronlynException Unfit(string name, JobDefinition job, Exception e)
            => RemoteOperations.Invalid($"The body of the webhook '{name}' does not fit the payload of the job '{job.Name}': {e.Message}");

        /// <summary>The body, read up to <paramref name="limit"/> bytes and no further; null when it is larger.</summary>
        private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, int limit, CancellationToken cancellationToken)
        {
            if (request.ContentLength > limit)
            {
                return null;
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    return null;
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }

            return buffer.ToArray();
        }

        /// <summary>The caller of a Cronlyn API key; throws <see cref="CronlynErrorCodes.WebhookSignature"/> without a valid one.</summary>
        private static async Task<ClaimsPrincipal> AuthenticateAsync(HttpContext http, string name)
        {
            var schemes = http.RequestServices.GetRequiredService<IAuthenticationSchemeProvider>();
            if (await schemes.GetSchemeAsync(CronlynApiKeys.Scheme) is not null
                && await http.AuthenticateAsync(CronlynApiKeys.Scheme) is { Succeeded: true, Principal: { } user })
            {
                return user;
            }

            throw new CronlynException(
                CronlynErrorCodes.WebhookSignature,
                $"The webhook '{name}' was refused: it needs a valid API key.",
                "Send a Cronlyn API key with jobs:write in X-Api-Key or Authorization: Bearer; configure keys with cronlyn.AddSecurity(s => s.AddApiKeys(...)).");
        }

        /// <summary>Why the API key's caller may not enqueue the job: no <c>jobs:write</c>, or an <c>Authorize</c> rule; null when it may.</summary>
        private static async Task<CronlynException?> RefusalAsync(IServiceProvider services, ClaimsPrincipal user, JobDefinition job, CancellationToken cancellationToken)
        {
            var authorization = services.GetRequiredService<CronlynAuthorization>();
            if (!authorization.GetPermissions(user).HasFlag(CronlynPermissions.JobsWrite))
            {
                return RemoteGate.Forbidden(OperationIds.ScheduleJob, CronlynPermissions.JobsWrite, authorization.IsConfigured);
            }

            var target = await JobTargets.OfNameAsync(job.Name, services.GetRequiredService<IJobStorage>(), services.GetRequiredService<JobRegistry>(), cancellationToken);
            return authorization.RulesAllow(user, CronlynAction.Schedule, target) ? null : RemoteGate.ForbiddenByRule(OperationIds.ScheduleJob, target);
        }
    }
}

namespace Microsoft.AspNetCore.Builder
{
    /// <summary>Maps Cronlyn's HTTP API (<c>MapCronlynApi</c>).</summary>
    public static class CronlynApiEndpointExtensions
    {
        /// <summary>
        /// Maps the HTTP API's routes under <paramref name="path"/><c>/v1</c>, with its OpenAPI document at <c>/v1/openapi.json</c>; every
        /// route requires an authenticated caller.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Cronlyn, or its HTTP API (<c>cronlyn.AddApi()</c>), is not registered; or this application sends its jobs to another API (<c>UseApi</c>).
        /// </exception>
        public static IEndpointConventionBuilder MapCronlynApi(this IEndpointRouteBuilder endpoints, string path = "/cronlyn/api")
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            EnsureApi(endpoints.ServiceProvider, nameof(MapCronlynApi));
            var group = RemoteEndpoints.RequireCaller(endpoints.MapGroup(path.TrimEnd('/') + "/v1"), endpoints.ServiceProvider);
            foreach (var route in ApiRoutes.All)
            {
                group.MapMethods(route.Path, [route.Method], new RequestDelegate(http => ApiPipeline.HandleAsync(http, route)))
                    .WithName(route.OperationId);
            }

            var document = ApiDocument.Write(path.TrimEnd('/') + "/v1");
            group.MapGet("/openapi.json", new RequestDelegate(http =>
            {
                http.Response.ContentType = "application/json; charset=utf-8";
                return http.Response.Body.WriteAsync(document, http.RequestAborted).AsTask();
            }));
            return group;
        }

        /// <summary>
        /// Maps <c>POST </c><paramref name="path"/><c>/{name}</c> for the webhooks of <c>job.RunOnWebhook</c>, and returns a builder whose
        /// endpoint conventions (<c>RequireRateLimiting</c>, <c>RequireHost</c>) apply to every webhook. Each webhook verifies its own sender.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Cronlyn, or its HTTP API (<c>cronlyn.AddApi()</c>), is not registered; or this application sends its jobs to another API (<c>UseApi</c>).
        /// </exception>
        public static IEndpointConventionBuilder MapCronlynWebhooks(this IEndpointRouteBuilder endpoints, string path = "/cronlyn/hooks")
        {
            ArgumentNullException.ThrowIfNull(endpoints);
            EnsureApi(endpoints.ServiceProvider, nameof(MapCronlynWebhooks));
            var hooks = endpoints.ServiceProvider.GetRequiredService<Cronlyn.JobRegistry>().All
                .Where(j => j.Options.Webhook is not null)
                .ToDictionary(j => j.Options.Webhook!.Name, StringComparer.Ordinal);
            // The metadata lets the API key scheme answer here, for the webhooks of RequireApiKey; the others never read the caller.
            var group = endpoints.MapGroup(path.TrimEnd('/')).WithMetadata(new RemoteEndpointMetadata());
            group.MapMethods("/{name}", ["POST"], new RequestDelegate(http => WebhookPipeline.HandleAsync(http, hooks)));
            return group;
        }

        /// <summary>Throws when Cronlyn or its HTTP API is not registered, or when the application has no storage (<c>UseApi</c>).</summary>
        private static void EnsureApi(IServiceProvider services, string method)
        {
            Cronlyn.CronlynRegistration.EnsureRegistered(services, method);
            if (services.GetService<RemoteApiClient>() is not null)
            {
                throw new InvalidOperationException($"{method} needs storage: this application sends its jobs to another Cronlyn API with UseApi.");
            }

            if (services.GetService<ApiRegistration>() is null)
            {
                throw new InvalidOperationException("The Cronlyn HTTP API is not registered: call cronlyn.AddApi() in AddCronlyn.");
            }
        }
    }
}
