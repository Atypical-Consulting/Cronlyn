using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Cronlyn.Api;
using Cronlyn.Remote;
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

        private static Task WriteProblemAsync(HttpContext http, int status, CronlynException e)
        {
            http.Response.StatusCode = status;
            var problem = new CronlynProblem(
                e.HelpLink ?? $"https://cronlyn.dev/errors/{e.Code}", ReasonPhrases.GetReasonPhrase(status), status, e.Message, e.Code, e.Fix, http.Request.PathBase + http.Request.Path);
            return http.Response.WriteAsJsonAsync(problem, RemoteJson.Default.CronlynProblem, "application/problem+json", http.RequestAborted);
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
            Cronlyn.CronlynRegistration.EnsureRegistered(endpoints.ServiceProvider, nameof(MapCronlynApi));
            if (endpoints.ServiceProvider.GetService<RemoteApiClient>() is not null)
            {
                throw new InvalidOperationException("MapCronlynApi needs storage: this application sends its jobs to another Cronlyn API with UseApi.");
            }

            if (endpoints.ServiceProvider.GetService<ApiRegistration>() is null)
            {
                throw new InvalidOperationException("The Cronlyn HTTP API is not registered: call cronlyn.AddApi() in AddCronlyn.");
            }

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
    }
}
