using System.Text.Json.Nodes;

namespace Cronlyn;

/// <summary>A job's options, set in the delegate of its <c>Add&lt;ClassName&gt;Job</c> method.</summary>
public class JobBuilder
{
    private readonly List<string> _roles = [];

    /// <summary>Adds a role the job's nodes need (<see cref="JobBuilderExtensions.RequireRole{T}"/>).</summary>
    internal void AddRole(string role) => _roles.Add(role);

    /// <summary>
    /// Creates a builder with the default options, to unit-test a job's configuring delegate; it registers nothing and is not
    /// validated until a delegate is passed to registration.
    /// </summary>
    public JobBuilder()
    {
    }

    /// <summary>The recurring jobs declared in code with <c>RunOn</c>, in order; a null name is the job's own name.</summary>
    internal List<DeclaredSchedule> Schedules { get; } = [];

    /// <summary>
    /// How many catch-up executions the job's recurring jobs get for occurrences missed while no node was up (later than
    /// <see cref="CronlynBuilder.MisfireThreshold"/>). <see cref="MisfirePolicy.RunOnce"/> by default.
    /// </summary>
    public MisfirePolicy Misfire { get; set; } = MisfirePolicy.RunOnce;

    /// <summary>What happens when an occurrence comes due while the previous run of the same recurring job is still running. <see cref="OverlapPolicy.Skip"/> by default.</summary>
    public OverlapPolicy Overlap { get; set; } = OverlapPolicy.Skip;

    /// <summary>How a failing execution is retried. <see cref="RetryPolicy.Default"/> by default.</summary>
    public RetryPolicy Retry { get; set; } = RetryPolicy.Default;

    /// <summary>
    /// How long the job's finished executions are kept, shorter or longer than <see cref="CronlynBuilder.Retention"/>; null (the default) follows it.
    /// Dead-lettered executions are kept whatever the value. Zero or less stops the app at startup.
    /// </summary>
    public TimeSpan? Retention { get; set; }

    /// <summary>No timeout by default.</summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary><c>null</c> means <c>default</c>.</summary>
    public string? Queue { get; set; }

    /// <summary>At most this many executions of the job at a time, across all nodes.</summary>
    public int? MaxConcurrency { get; set; }

    /// <summary>At most this many executions at a time per concurrency key, across all nodes.</summary>
    internal int? MaxConcurrencyPerKey { get; private protected set; }

    /// <summary>Computes the concurrency key from the payload object.</summary>
    internal Func<object?, string>? ConcurrencyKeySelector { get; private protected set; }

    /// <summary>A job still waiting after this long is <see cref="JobState.Expired"/>.</summary>
    public TimeSpan? TimeToLive { get; set; }

    /// <summary>At most this many executions start per window, across all nodes, per rate-limit key; set with <see cref="JobBuilderExtensions.RateLimit{T}"/>.</summary>
    internal (int Executions, TimeSpan Per)? ExecutionRateLimit { get; set; }

    /// <summary>Computes the rate-limit key from the payload object, for every per-window limit of the job.</summary>
    internal Func<object?, string>? RateLimitKeySelector { get; private protected set; }

    /// <summary>The roles a node must all have to run the job, added with <see cref="JobBuilderExtensions.RequireRole{T}"/>.</summary>
    public IReadOnlyList<string> RequiredRoles => _roles;

    /// <summary>The current payload schema version. A payload stored without a version is version 1.</summary>
    public int PayloadVersion { get; set; } = 1;

    internal List<PayloadMigration> PayloadMigrations { get; } = [];

    /// <summary>Options owned by other packages (for example <c>Cronlyn.AI</c>'s token budget), set through their extension members.</summary>
    internal IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>The dates (in the schedule's time zone) on which the job does not run, from <see cref="JobBuilderExtensions.SkipOn{T}(T, DateOnly[])"/>.</summary>
    internal Engine.CalendarDefinition SkipDates { get; } = new(null);

    /// <summary>The calendars (<see cref="CronlynBuilder.AddCalendar(string, Action{CalendarBuilder})"/>) whose blocked times skip the job's executions.</summary>
    internal List<string> SkipCalendars { get; } = [];

    /// <summary>The calendars whose blocked times postpone the job's executions.</summary>
    internal List<string> PostponeCalendars { get; } = [];

    /// <summary>Adds a recurring job declared in code.</summary>
    internal void AddSchedule(string? recurringJobName, RecurringSchedule schedule, object? payload)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (recurringJobName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(recurringJobName);
        }

        Schedules.Add(new DeclaredSchedule(recurringJobName, schedule, payload));
    }

    /// <summary>The longest the job may go without a success before its <c>cronlyn-job:&lt;name&gt;</c> health check reports <c>Unhealthy</c>. Null: no health check.</summary>
    public TimeSpan? SuccessWindow { get; internal set; }

    /// <summary>The alert channels this job sends its messages to; null: the default channels; empty: none.</summary>
    public IReadOnlyList<string>? AlertChannels { get; set; }

    /// <summary>How many dead-lettered executions in a row make the job "failing" and alert its channels. 1 by default.</summary>
    public int FailingAfter
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = 1;

    /// <summary>An execution running longer than this is "slow" and alerts the job's channels; null (the default): never.</summary>
    public TimeSpan? SlowAfter { get; set; }

    internal Engine.SuccessDeadline? Deadline { get; set; }

    /// <summary>Where the job sends its result (<c>job.SendResultTo</c>); null: nowhere.</summary>
    internal Engine.ResultTarget? ResultTarget { get; set; }

    /// <summary>The webhook that enqueues the job (<c>job.RunOnWebhook</c>); null: none.</summary>
    internal WebhookTrigger? Webhook { get; set; }

    /// <summary>The poll that enqueues the job (<c>job.RunOnPoll</c>); null: none.</summary>
    internal PollTrigger? Poll { get; set; }

    /// <summary>The folder whose files enqueue the job (<c>job.RunOnFiles</c>); null: none.</summary>
    internal FileTriggerOptions? Files { get; set; }
}

/// <summary>
/// The fluent options of every job, as extensions that return the builder they were called on, so a chain keeps its payload type
/// (<c>job.RunOn(...).RateLimit(...).RunOn(...)</c> stays a <see cref="JobBuilder{TPayload}"/>).
/// </summary>
public static class JobBuilderExtensions
{
    /// <summary>
    /// The job does not run on these dates, in its schedule's time zone: each execution due on one is recorded as
    /// <see cref="JobState.Skipped"/>, with the reason in its metadata (<c>cronlyn.skip_reason</c>).
    /// </summary>
    public static T SkipOn<T>(this T job, params DateOnly[] dates)
        where T : JobBuilder
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(dates);
        job.SkipDates.Dates.UnionWith(dates);
        return job;
    }

    /// <summary>
    /// Every execution of the job due at a time the calendar blocks is recorded as <see cref="JobState.Skipped"/>; the calendar is added with
    /// <see cref="CronlynBuilder.AddCalendar(string, Action{CalendarBuilder})"/>, and an unknown name fails the start.
    /// </summary>
    public static T SkipOn<T>(this T job, string calendar)
        where T : JobBuilder
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(calendar);
        job.SkipCalendars.Add(calendar);
        return job;
    }

    /// <summary>
    /// Every execution of the job due at a time the calendar blocks is due at the next instant no calendar of the execution blocks (within 366
    /// days, else it is skipped); an unknown name fails the start.
    /// </summary>
    public static T PostponeOn<T>(this T job, string calendar)
        where T : JobBuilder
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(calendar);
        job.PostponeCalendars.Add(calendar);
        return job;
    }

    /// <summary>Declares the recurring job named after the job, on a cron schedule (5 fields, or 6 with seconds first) in an IANA time zone (UTC by default).</summary>
    public static T RunOn<T>(this T job, string cron, string? timeZone = null)
        where T : JobBuilder
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(cron);
        job.AddSchedule(null, new RecurringSchedule { Cron = cron, TimeZone = timeZone }, null);
        return job;
    }

    /// <summary>Declares a recurring job of the job; <paramref name="recurringJobName"/> null names it after the job. Two declarations with the same name fail the start.</summary>
    public static T RunOn<T>(this T job, RecurringSchedule schedule, string? recurringJobName = null)
        where T : JobBuilder
    {
        ArgumentNullException.ThrowIfNull(job);
        job.AddSchedule(recurringJobName, schedule, null);
        return job;
    }

    /// <summary>
    /// At most <paramref name="executions"/> executions start per window of <paramref name="per"/> (fixed windows aligned on the UTC clock),
    /// across all nodes, and per key when the job has a rate-limit key. A job over the limit is rescheduled at the start of the next window,
    /// without counting toward its retry policy.
    /// </summary>
    public static T RateLimit<T>(this T job, int executions, TimeSpan per)
        where T : JobBuilder
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(executions, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(per, TimeSpan.Zero);
        job.ExecutionRateLimit = (executions, per);
        return job;
    }

    /// <summary>The job only runs on nodes with this role.</summary>
    public static T RequireRole<T>(this T job, string role)
        where T : JobBuilder
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        job.AddRole(role);
        return job;
    }

    /// <summary>
    /// Gives the job a <c>cronlyn-job:&lt;name&gt;</c> health check (registered by <c>AddHealthChecks().AddCronlyn()</c>): <c>Unhealthy</c> when its last
    /// success is older than <paramref name="window"/>, <c>Degraded</c> when the last occurrence of a recurring job did not run.
    /// </summary>
    public static T RequireSuccessWithin<T>(this T job, TimeSpan window)
        where T : JobBuilder
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        job.SuccessWindow = window;
        return job;
    }

    /// <summary>
    /// Requires the job to succeed before each occurrence of a cron expression: at an occurrence plus the grace, in the time zone, a job that has
    /// not succeeded since the previous occurrence is reported Unhealthy and alerts its channels. Registers the <c>cronlyn-job:&lt;name&gt;</c>
    /// health check.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <param name="deadlineCron">The deadlines, as a cron expression, for example <c>0 7 * * 1-5</c> for 07:00 on weekdays.</param>
    /// <param name="timeZone">The IANA time zone the deadlines are read in; null for UTC.</param>
    /// <param name="grace">How long after each deadline the job is still on time; none by default.</param>
    /// <returns>The job.</returns>
    public static T RequireSuccessBy<T>(this T job, string deadlineCron, string? timeZone = null, TimeSpan grace = default)
        where T : JobBuilder
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(deadlineCron);
        ArgumentOutOfRangeException.ThrowIfLessThan(grace, TimeSpan.Zero);
        Engine.CronSchedule.Parse(deadlineCron, timeZone); // an invalid cron or time zone fails the registration
        job.Deadline = new Engine.SuccessDeadline(deadlineCron, timeZone, grace);
        return job;
    }

    /// <summary>
    /// Enqueues the job once per file that lands at the top of <paramref name="folder"/> and matches <paramref name="pattern"/>, once the file is
    /// unchanged on two scans in a row: the file is renamed into <c>&lt;folder&gt;/.cronlyn/work</c> first, so it is taken once across nodes, and is
    /// moved to <see cref="FileTriggerOptions.DoneFolder"/> or deleted once its job succeeds. Names starting with <c>.</c> are ignored.
    /// </summary>
    /// <param name="job">The job, whose payload is an <see cref="IncomingFile"/>.</param>
    /// <param name="folder">The inbox, which must exist when the node starts and be writable.</param>
    /// <param name="pattern">The file names to take, with <c>*</c> and <c>?</c> as <see cref="Directory.EnumerateFiles(string, string)"/> reads them.</param>
    /// <param name="configure">Sets the scan interval and what happens to a file after success.</param>
    /// <returns>The job.</returns>
    public static JobBuilder<IncomingFile> RunOnFiles(this JobBuilder<IncomingFile> job, string folder, string pattern = "*", Action<FileTriggerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        var files = new FileTriggerOptions(folder, pattern);
        configure?.Invoke(files);
        job.Files = files;
        job.RunOnPoll(files.Every, (poll, cancellationToken) => Engine.FileTriggers.ScanAsync(poll, files, cancellationToken));
        job.Poll = job.Poll! with { KeyTag = Engine.FileTriggers.ClaimTag };
        return job;
    }

    /// <summary>
    /// Each time the job succeeds, the delivery job <c>&lt;name&gt;:send</c> POSTs its result as JSON to <paramref name="path"/> of the named
    /// HttpClient, retried, replayed and alerted like any job; a job that returns no result fails the start.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <param name="httpClientName">The name of an HttpClient registered with <c>AddHttpClient</c>, with an absolute https:// base address (http:// on loopback only).</param>
    /// <param name="path">The path resolved against the client's base address, for example <c>api/orders</c>.</param>
    /// <param name="signingSecret">A Standard Webhooks secret (<c>whsec_</c> and the base64 key) that signs each request; null: unsigned.</param>
    /// <returns>The job.</returns>
    public static T SendResultTo<T>(this T job, string httpClientName, string path, string? signingSecret = null)
        where T : JobBuilder
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrWhiteSpace(httpClientName);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        job.ResultTarget = new Engine.ResultTarget(httpClientName, path, signingSecret);
        return job;
    }
}

/// <summary>The options of a job that takes a <typeparamref name="TPayload"/>.</summary>
public sealed class JobBuilder<TPayload> : JobBuilder
{
    /// <summary>
    /// Creates a builder with the default options, to unit-test a job's configuring delegate; it registers nothing and is not
    /// validated until a delegate is passed to registration.
    /// </summary>
    public JobBuilder()
    {
    }

    /// <summary>Declares the recurring job named after the job, on a cron schedule, with the payload each occurrence receives.</summary>
    public JobBuilder<TPayload> RunOn(string cron, string? timeZone = null, TPayload? payload = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cron);
        AddSchedule(null, new RecurringSchedule { Cron = cron, TimeZone = timeZone }, payload);
        return this;
    }

    /// <summary>
    /// Declares a recurring job of the job, with the payload each occurrence receives; <paramref name="recurringJobName"/> null names it after
    /// the job. Two declarations with the same name fail the start.
    /// </summary>
    public JobBuilder<TPayload> RunOn(RecurringSchedule schedule, string? recurringJobName = null, TPayload? payload = default)
    {
        AddSchedule(recurringJobName, schedule, payload);
        return this;
    }

    /// <summary>
    /// Enqueues the job when another system posts to the webhook <paramref name="name"/> (<c>POST /cronlyn/hooks/{name}</c>, mapped by
    /// <c>app.MapCronlynWebhooks()</c>), once per delivery id; <paramref name="configure"/> sets its verifier, exactly one, and optionally a map.
    /// </summary>
    public JobBuilder<TPayload> RunOnWebhook(string name, Action<WebhookOptions<TPayload>> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new WebhookOptions<TPayload>(name);
        configure(options);
        Webhook = options.Trigger;
        return this;
    }

    /// <summary>
    /// Runs <paramref name="poll"/> every <paramref name="every"/> (at least 1 second) as the recurring job <c>&lt;job&gt;:poll</c>, and enqueues the
    /// job once per item it returns, the item's key as idempotency key; the cursor it sets is saved once every item is enqueued.
    /// </summary>
    public JobBuilder<TPayload> RunOnPoll(TimeSpan every, Func<PollContext, CancellationToken, Task<IEnumerable<PollItem<TPayload>>>> poll)
    {
        ArgumentNullException.ThrowIfNull(poll);
        Poll = new PollTrigger(every, async (context, cancellationToken) =>
            [.. (await poll(context, cancellationToken)).Select(item => (item.Key, (object?)item.Payload))]);
        return this;
    }

    /// <summary>At most <paramref name="limit"/> executions at a time per key, across all nodes.</summary>
    public JobBuilder<TPayload> LimitConcurrency(int limit, Func<TPayload, string> perKey)
    {
        MaxConcurrencyPerKey = limit;
        ConcurrencyKeySelector = payload => perKey((TPayload)payload!);
        return this;
    }

    /// <summary>
    /// Applies the job's per-window limits per key computed from the payload (for example per tenant): its <see cref="JobBuilderExtensions.RateLimit{T}"/>,
    /// and with <c>Cronlyn.AI</c> its model's tokens per minute.
    /// </summary>
    public JobBuilder<TPayload> RateLimitKey(Func<TPayload, string> key)
    {
        ArgumentNullException.ThrowIfNull(key);
        RateLimitKeySelector = payload => key((TPayload)payload!);
        return this;
    }

    /// <summary>Migrates a stored payload's raw JSON from one schema version to the next.</summary>
    public JobBuilder<TPayload> MigratePayload(int from, int to, Func<JsonObject, JsonObject> migrate)
    {
        PayloadMigrations.Add(new PayloadMigration(from, to, migrate));
        return this;
    }
}

/// <summary>A recurring job declared in code: its name (null: the job's), schedule and payload object.</summary>
internal sealed record DeclaredSchedule(string? Name, RecurringSchedule Schedule, object? Payload);

internal sealed record PayloadMigration(int From, int To, Func<JsonObject, JsonObject> Migrate);
