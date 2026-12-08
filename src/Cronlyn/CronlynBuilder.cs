using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Cronlyn.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn;

/// <summary>Configures Cronlyn inside <c>AddCronlyn</c> or <c>AddCronlynClient</c>. Generated <c>Add&lt;ClassName&gt;Job</c> methods extend it.</summary>
public sealed class CronlynBuilder
{
    private readonly List<JobDefinition> _jobs = [];

    internal CronlynBuilder(IServiceCollection services, bool isClient)
    {
        Services = services;
        IsClient = isClient;
    }

    /// <summary>The application's service collection, for packages that extend the builder.</summary>
    public IServiceCollection Services { get; }

    /// <summary>True in client mode: the application stores jobs and never runs them.</summary>
    internal bool IsClient { get; }

    /// <summary>The calendars, by name: the times the jobs that name them (<c>SkipOn</c>, <c>PostponeOn</c>) do not run.</summary>
    internal Dictionary<string, Engine.CalendarDefinition> Calendars { get; } = [with(StringComparer.Ordinal)];

    /// <summary>The configuration sections <see cref="AddRecurringJobs"/> read recurring jobs from at startup.</summary>
    internal List<IConfiguration> RecurringJobSections { get; } = [];

    /// <summary>
    /// Adds dates to a named calendar (bank holidays, a closing period) that jobs can skip with <c>job.SkipOn("name")</c>: a shortcut for
    /// <c>AddCalendar(name, c =&gt; c.On(dates))</c>. Calling it again with the same name adds to the calendar.
    /// </summary>
    public CronlynBuilder AddCalendar(string name, IEnumerable<DateOnly> dates)
    {
        ArgumentNullException.ThrowIfNull(dates);
        return AddCalendar(name, calendar => calendar.On([.. dates]));
    }

    /// <summary>
    /// Adds a named calendar: the days, dates, daily windows and holidays during which the jobs that name it are skipped (<c>SkipOn</c>) or
    /// postponed (<c>PostponeOn</c>). Calling it again with the same name adds to the calendar.
    /// </summary>
    public CronlynBuilder AddCalendar(string name, Action<CalendarBuilder> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);
        if (!Calendars.TryGetValue(name, out var calendar))
        {
            Calendars[name] = calendar = new Engine.CalendarDefinition(name);
        }

        configure(new CalendarBuilder(calendar));
        return this;
    }

    /// <summary>
    /// Declares the recurring jobs of a configuration section at startup: each child is a recurring job named by its key, with <c>Job</c>, the
    /// <see cref="RecurringSchedule"/> properties, <c>Payload</c> (a JSON string) and <c>Enabled</c>. Read with indexers only (NativeAOT-safe);
    /// an invalid entry fails the start with its key path. An entry deleted or disabled is removed at the next start, if the section exists.
    /// </summary>
    public CronlynBuilder AddRecurringJobs(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        RecurringJobSections.Add(configuration);
        return this;
    }

    /// <summary>
    /// An occurrence later than this when the scheduler sees it was missed while no node was up: the job's <see cref="JobBuilder.Misfire"/>
    /// policy applies. Also used by the <c>Misfired</c> diagnosis and the job health checks. 1 minute by default; positive.
    /// </summary>
    public TimeSpan MisfireThreshold
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            field = value;
        }
    } = TimeSpan.FromMinutes(1);

    /// <summary>Queues by priority: a free worker always takes the next job from the first queue that has one.</summary>
    public IReadOnlyList<string> Queues { get; set; } = ["default"];

    /// <summary>How long an idempotency key deduplicates enqueues of the same job name. 24 hours by default.</summary>
    public TimeSpan IdempotencyWindow { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Succeeded, skipped, expired and cancelled executions older than this are deleted by the daily cleanup. 30 days by default.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>A node silent for this long is marked <see cref="NodeStatus.Dead"/> and its jobs are released. 60 seconds by default.</summary>
    public TimeSpan NodeTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>This node's identity and roles.</summary>
    public NodeOptions Node { get; } = new();

    /// <summary>Extra secret patterns, replaced by <c>[REDACTED]</c> whenever logs leave Cronlyn for an LLM or an agent.</summary>
    public IList<Regex> Redaction { get; } = [];

    /// <summary>The jobs registered so far.</summary>
    internal IReadOnlyList<JobDefinition> Jobs => _jobs;

    /// <summary>The permission model of the dashboard, the MCP server and approvals; see <see cref="AddSecurity"/>.</summary>
    internal CronlynAuthorization Authorization { get; } = new();

    /// <summary>
    /// Configures who may do what, from the dashboard and the MCP server, with any ASP.NET Core authentication scheme, and what agents may do
    /// (exposed job types, approvals, change cap). Once a permission setting is given, a user has only the permissions of the rules they match,
    /// and the dashboard no longer answers anonymous local requests; the agent settings alone keep the defaults.
    /// </summary>
    public CronlynBuilder AddSecurity(Action<CronlynSecurityBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var before = Authorization.PermissionSettings();
        configure(new CronlynSecurityBuilder(Services, Authorization));
        if (!Authorization.PermissionSettings().Equals(before))
        {
            Authorization.IsConfigured = true;
        }

        return this;
    }

    /// <summary>The API given to <see cref="UseApi"/>, if any.</summary>
    internal (Uri Address, CronlynApiClientOptions Options)? RemoteApi { get; private set; }

    /// <summary>
    /// Sends this application's jobs to another application's Cronlyn HTTP API instead of a storage: <see cref="IJobScheduler"/> then works
    /// over HTTP, and the application needs no storage credentials. For client mode only (<c>AddCronlynClient</c>): in <c>AddCronlyn</c>, it
    /// stops the app at startup. The server decides what the client may do: its key needs <c>jobs:write</c>, and the job types it enqueues
    /// must be exposed on the server.
    /// </summary>
    /// <param name="address">The API's address, the path given to <c>MapCronlynApi</c>, such as <c>https://jobs.example.com/cronlyn/api</c>.</param>
    /// <param name="configure">The API key, or the <see cref="HttpClient"/> to use.</param>
    public CronlynBuilder UseApi(Uri address, Action<CronlynApiClientOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        var options = new CronlynApiClientOptions();
        configure?.Invoke(options);
        var api = address.AbsoluteUri[^1] == '/' ? address : new Uri(address.AbsoluteUri + "/");
        RemoteApi = (api, options);
        Services.RemoveAll<IJobStorage>();
        Services.TryAddSingleton<Remote.RemoteApiClient>();
        Services.AddScoped<IJobScheduler>(services => new Remote.HttpJobScheduler(
            options.HttpClient?.Invoke(services) ?? services.GetRequiredService<Remote.RemoteApiClient>().Http,
            api,
            options.ApiKey,
            services.GetRequiredService<JobRegistry>(),
            services.GetRequiredService<TimeProvider>()));
        return this;
    }

    /// <summary>Stores jobs in memory: for tests and single-process tools. Everything is lost on restart.</summary>
    public CronlynBuilder UseInMemory()
    {
        Services.RemoveAll<IJobStorage>();
        Services.AddSingleton<IJobStorage, InMemoryJobStorage>();
        return this;
    }

    /// <summary>Adds a middleware that runs around every execution, in registration order, inside the execution's DI scope.</summary>
    public CronlynBuilder UseMiddleware<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>()
        where TMiddleware : class, IJobMiddleware
    {
        Services.AddScoped<IJobMiddleware, TMiddleware>();
        return this;
    }

    /// <summary>
    /// Registers an enqueue filter, run before every new job is stored, in registration order, resolved from the DI scope of the code that
    /// creates the job. It can add tags, set the tenant, or refuse the job by throwing.
    /// </summary>
    /// <typeparam name="TFilter">The filter type, created by DI with a scoped lifetime.</typeparam>
    /// <returns>This builder.</returns>
    public CronlynBuilder AddEnqueueFilter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TFilter>()
        where TFilter : class, IEnqueueFilter
    {
        Services.AddScoped<IEnqueueFilter, TFilter>();
        return this;
    }

    /// <summary>
    /// Registers an event handler, told about each change of a job's state once the storage has recorded it, in process, at most once, on a
    /// background loop, each call in a new DI scope.
    /// </summary>
    /// <typeparam name="THandler">The handler type, created by DI with a scoped lifetime.</typeparam>
    /// <returns>This builder.</returns>
    public CronlynBuilder AddEventHandler<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>()
        where THandler : class, IJobEventHandler
    {
        Services.AddScoped<IJobEventHandler, THandler>();
        return this;
    }

    /// <summary>
    /// Registers the application's retry policy provider, asked at each failed attempt for the policy that replaces the job's own
    /// <see cref="JobBuilder.Retry"/>; a second call replaces the first provider.
    /// </summary>
    /// <typeparam name="TProvider">The provider type, created by DI with a scoped lifetime.</typeparam>
    /// <returns>This builder.</returns>
    public CronlynBuilder AddRetryPolicyProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
        where TProvider : class, IRetryPolicyProvider
    {
        Services.RemoveAll<IRetryPolicyProvider>();
        Services.AddScoped<IRetryPolicyProvider, TProvider>();
        return this;
    }

    internal CronlynAlertsBuilder Alerts { get; } = new();

    /// <summary>
    /// Configures alerts: the Slack, Microsoft Teams and webhook channels that hear when a job keeps failing, misses its deadline or runs too
    /// long, and when it recovers.
    /// </summary>
    /// <param name="configure">Registers the channels and the default ones.</param>
    /// <returns>This builder.</returns>
    public CronlynBuilder AddAlerts(Action<CronlynAlertsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(Alerts);
        return this;
    }

    /// <summary>Registers a job with no payload. Generated <c>Add&lt;ClassName&gt;Job</c> methods call this.</summary>
    public CronlynBuilder AddJob<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob>(
        string name, Action<JobBuilder>? configure = null)
        where TJob : class, IJob
    {
        var options = new JobBuilder();
        configure?.Invoke(options);
        return Add<TJob>(new JobDefinition(name, typeof(TJob), null, null, null, null, options,
            invoker: async (services, context, _, cancellationToken) =>
            {
                await services.GetRequiredService<TJob>().ExecuteAsync(context, cancellationToken);
                return null;
            },
            serializePayload: null));
    }

    /// <summary>
    /// Registers a job without a payload and without a class: <paramref name="handler"/> runs each execution, and takes its services from
    /// <see cref="JobContext.Services"/>, the execution's own scope. Enqueue it by name.
    /// </summary>
    public CronlynBuilder AddJob(string name, Func<JobContext, CancellationToken, Task> handler, Action<JobBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var options = new JobBuilder();
        configure?.Invoke(options);
        return Add(new JobDefinition(name, typeof(DelegateJob), null, null, null, null, options,
            invoker: async (_, context, _, cancellationToken) =>
            {
                await handler(context, cancellationToken);
                return null;
            },
            serializePayload: null));
    }

    /// <summary>The job type of a job registered as a delegate: it has no class of its own.</summary>
    private sealed class DelegateJob;

    /// <summary>Registers a job with a payload, serialized with source-generated JSON metadata (NativeAOT-safe). Generated methods call this.</summary>
    public CronlynBuilder AddJob<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob, TPayload>(
        string name, JsonTypeInfo<TPayload> payloadTypeInfo, Action<JobBuilder<TPayload>>? configure = null)
        where TJob : class, IJob<TPayload>
    {
        var options = new JobBuilder<TPayload>();
        configure?.Invoke(options);
        return Add<TJob>(new JobDefinition(name, typeof(TJob), typeof(TPayload), null, payloadTypeInfo, null, options,
            invoker: async (services, context, payloadJson, cancellationToken) =>
            {
                var payload = Deserialize(payloadJson, payloadTypeInfo);
                await services.GetRequiredService<TJob>().ExecuteAsync(payload, context, cancellationToken);
                return null;
            },
            serializePayload: payload => SerializePayload(name, payload, payloadTypeInfo)));
    }

    /// <summary>Registers a job with a payload and a result (for chains). Generated methods call this.</summary>
    public CronlynBuilder AddJob<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob, TPayload, TResult>(
        string name, JsonTypeInfo<TPayload> payloadTypeInfo, JsonTypeInfo<TResult> resultTypeInfo, Action<JobBuilder<TPayload>>? configure = null)
        where TJob : class, IJob<TPayload, TResult>
    {
        var options = new JobBuilder<TPayload>();
        configure?.Invoke(options);
        return Add<TJob>(new JobDefinition(name, typeof(TJob), typeof(TPayload), typeof(TResult), payloadTypeInfo, resultTypeInfo, options,
            invoker: async (services, context, payloadJson, cancellationToken) =>
            {
                var payload = Deserialize(payloadJson, payloadTypeInfo);
                var result = await services.GetRequiredService<TJob>().ExecuteAsync(payload, context, cancellationToken);
                return JsonSerializer.Serialize(result, resultTypeInfo);
            },
            serializePayload: payload => SerializePayload(name, payload, payloadTypeInfo)));
    }

    /// <summary>Registers a job with a payload using reflection-based JSON. For tests and non-AOT apps; prefer the generated method.</summary>
    [RequiresUnreferencedCode("Uses reflection-based JSON serialization. Use the generated Add<ClassName>Job method or pass a JsonTypeInfo.")]
    [RequiresDynamicCode("Uses reflection-based JSON serialization. Use the generated Add<ClassName>Job method or pass a JsonTypeInfo.")]
    public CronlynBuilder AddJob<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob, TPayload>(
        string name, Action<JobBuilder<TPayload>>? configure = null)
        where TJob : class, IJob<TPayload>
        => AddJob<TJob, TPayload>(name, WebTypeInfo<TPayload>(), configure);

    /// <summary>Registers a job with a payload and a result using reflection-based JSON. For tests and non-AOT apps.</summary>
    [RequiresUnreferencedCode("Uses reflection-based JSON serialization. Use the generated Add<ClassName>Job method or pass a JsonTypeInfo.")]
    [RequiresDynamicCode("Uses reflection-based JSON serialization. Use the generated Add<ClassName>Job method or pass a JsonTypeInfo.")]
    public CronlynBuilder AddJob<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob, TPayload, TResult>(
        string name, Action<JobBuilder<TPayload>>? configure = null)
        where TJob : class, IJob<TPayload, TResult>
        => AddJob<TJob, TPayload, TResult>(
            name,
            WebTypeInfo<TPayload>(),
            WebTypeInfo<TResult>(),
            configure);

    private CronlynBuilder Add<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TJob>(JobDefinition definition)
        where TJob : class
    {
        Add(definition);
        Services.TryAddScoped<TJob>();
        return this;
    }

    internal CronlynBuilder Add(JobDefinition definition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name, nameof(definition));
        if (_jobs.Any(j => j.Name == definition.Name))
        {
            throw new InvalidOperationException($"CRN001: Duplicate job name '{definition.Name}'.");
        }

        _jobs.Add(definition);
        return this;
    }

    private static TPayload Deserialize<TPayload>(string? json, JsonTypeInfo<TPayload> typeInfo)
        => json is null ? default! : JsonSerializer.Deserialize(json, typeInfo)!;

    internal static string SerializePayload<TPayload>(string jobName, object? payload, JsonTypeInfo<TPayload> typeInfo)
    {
        if (payload is not TPayload && !(payload is null && default(TPayload) is null))
        {
            throw new ArgumentException(
                $"CRN031: Payload type {payload?.GetType().Name ?? "null"} does not match job '{jobName}', which expects {typeof(TPayload).Name}.",
                nameof(payload));
        }

        return JsonSerializer.Serialize((TPayload)payload!, typeInfo);
    }

    // JsonSerializerOptions.GetTypeInfo<T>() is new in .NET 11; the cast does the same on .NET 10.
    [RequiresUnreferencedCode("Uses reflection-based JSON serialization.")]
    [RequiresDynamicCode("Uses reflection-based JSON serialization.")]
    private static JsonTypeInfo<T> WebTypeInfo<T>() =>
#if NET11_0_OR_GREATER
        JsonSerializerOptions.Web.GetTypeInfo<T>();
#else
        (JsonTypeInfo<T>)JsonSerializerOptions.Web.GetTypeInfo(typeof(T));
#endif
}

/// <summary>This node's identity, roles and worker count.</summary>
public sealed class NodeOptions
{
    /// <summary>This node's id in storage and the dashboard.</summary>
    public string Name { get; set; } = $"{Environment.MachineName}-{Guid.NewGuid().ToString("N")[..6]}";

    /// <summary>A job that requires a role only runs on nodes with that role.</summary>
    public IReadOnlyList<string> Roles { get; set; } = [];

    /// <summary>
    /// The only queues this node claims jobs from, still in the priority order of <see cref="CronlynBuilder.Queues"/>; null (the default) for
    /// every queue. An empty list stops the app at startup.
    /// </summary>
    public IReadOnlyList<string>? Queues { get; set; }

    /// <summary>How many jobs this node runs at the same time. 5 per processor, at most 20, by default.</summary>
    public int Workers { get; set; } = Math.Min(Environment.ProcessorCount * 5, 20);
}

/// <summary>A job registered in code.</summary>
internal sealed class JobDefinition
{
    internal JobDefinition(
        string name,
        Type jobType,
        Type? payloadType,
        Type? resultType,
        JsonTypeInfo? payloadTypeInfo,
        JsonTypeInfo? resultTypeInfo,
        JobBuilder options,
        JobInvoker invoker,
        Func<object?, string>? serializePayload)
    {
        Name = name;
        JobType = jobType;
        PayloadType = payloadType;
        ResultType = resultType;
        PayloadTypeInfo = payloadTypeInfo;
        ResultTypeInfo = resultTypeInfo;
        Options = options;
        Invoker = invoker;
        SerializePayloadCore = serializePayload;
    }

    /// <summary>The job's unique name, stored with each execution.</summary>
    public string Name { get; }

    internal Type JobType { get; }

    /// <summary>The payload type, or null for a job with no payload.</summary>
    public Type? PayloadType { get; }

    /// <summary>The result type, or null for a job with no result.</summary>
    public Type? ResultType { get; }

    /// <summary>The payload's JSON metadata: deserialize MCP input, export a JSON schema (<c>JsonSchemaExporter</c>).</summary>
    public JsonTypeInfo? PayloadTypeInfo { get; }

    /// <summary>The result's JSON metadata, or null for a job with no result.</summary>
    public JsonTypeInfo? ResultTypeInfo { get; }

    /// <summary>The options set in the registration delegate.</summary>
    public JobBuilder Options { get; }

    /// <summary>Resolves the job from the execution scope, deserializes the payload, runs it and returns the result as JSON.</summary>
    internal JobInvoker Invoker { get; }

    internal Func<object?, string>? SerializePayloadCore { get; }

    /// <summary>Serializes a payload, checking its type at runtime (the CRN031 check).</summary>
    internal string? SerializePayload(object? payload) => SerializePayloadCore?.Invoke(payload)
        ?? (payload is null ? null : throw new ArgumentException($"Job '{Name}' takes no payload.", nameof(payload)));
}

internal delegate Task<string?> JobInvoker(IServiceProvider services, JobContext context, string? payloadJson, CancellationToken cancellationToken);

/// <summary>The jobs registered in code, by name and by type.</summary>
internal sealed class JobRegistry(IEnumerable<JobDefinition> jobs)
{
    private readonly Dictionary<string, JobDefinition> _byName = jobs.ToDictionary(j => j.Name, StringComparer.Ordinal);

    /// <summary>Every registered job.</summary>
    public IReadOnlyCollection<JobDefinition> All => _byName.Values;

    /// <summary>The job registered under this name, or null.</summary>
    public JobDefinition? Find(string name) => _byName.GetValueOrDefault(name);

    /// <summary>The job registered for this job class, or null.</summary>
    public JobDefinition? Find(Type jobType) => _byName.Values.FirstOrDefault(j => j.JobType == jobType);

    /// <summary>The job registered for <typeparamref name="TJob"/>; throws when it is not registered.</summary>
    public JobDefinition Get<TJob>() => Find(typeof(TJob))
        ?? throw new InvalidOperationException($"{typeof(TJob).Name} is not registered. Call cronlyn.{RegistrationMethodName(typeof(TJob))}().");

    /// <summary>The method the source generator emits for a job class: <c>Add{Class}</c> when the name is longer than three characters and ends in <c>Job</c> (counted once), else <c>Add{Class}Job</c>. Mirrors <c>JobRegistrationGenerator.MethodName</c>, which lives in the netstandard2.0 generator.</summary>
    internal static string RegistrationMethodName(Type jobType)
        => jobType.Name.Length > 3 && jobType.Name.EndsWith("Job", StringComparison.Ordinal) ? $"Add{jobType.Name}" : $"Add{jobType.Name}Job";
}
