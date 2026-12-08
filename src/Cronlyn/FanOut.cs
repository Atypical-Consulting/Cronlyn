using System.Text.Json;
using System.Text.Json.Serialization;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn;

/// <summary>When the merge job of a fan-out runs.</summary>
public enum FanInPolicy
{
    /// <summary>The merge job runs once every branch has succeeded. One dead-lettered branch fails the fan-out and the merge job never runs.</summary>
    AllMustSucceed,

    /// <summary>The merge job runs once every branch has finished; a branch that did not succeed gives <c>null</c> in its place.</summary>
    AllComplete,
}

/// <summary>Where a fan-out stands.</summary>
public enum FanOutState
{
    /// <summary>Branches are still running; the merge job is not enqueued yet.</summary>
    Running,
    /// <summary>The fan-in condition was met and the merge job was enqueued.</summary>
    Succeeded,
    /// <summary>A branch failed under <see cref="FanInPolicy.AllMustSucceed"/>; the merge job never runs.</summary>
    Failed,
    /// <summary>Cancelled by <see cref="FanOutScheduler.CancelAsync"/>: its waiting branches were cancelled, its running ones asked to stop; the merge job never runs.</summary>
    Cancelled,
}

/// <summary>The idempotency key and tags of one fan-out branch, chosen by the selector of <see cref="FanOutScheduler.FanOut{TJob}(IEnumerable{object}, Func{object, int, FanOutBranchOptions?})"/>.</summary>
public sealed record FanOutBranchOptions
{
    /// <summary>The branch's idempotency key: a job that already holds it (within the idempotency window) is reused instead of running again. Null keeps the default key. Keys starting with <c>cronlyn-</c> are reserved.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>The branch's tags, checked like <see cref="EnqueueOptions.Tags"/>; null for none.</summary>
    public IReadOnlyDictionary<string, string>? Tags { get; init; }
}

/// <summary>A fan-out: its branches, its merge job, and where it stands.</summary>
public sealed record FanOutStatus
{
    /// <summary>The fan-out's id, returned by <see cref="FanOut.EnqueueAsync"/>.</summary>
    public required Guid Id { get; init; }

    /// <summary>Where the fan-out stands.</summary>
    public required FanOutState State { get; init; }

    /// <summary>When the merge job runs.</summary>
    public required FanInPolicy Policy { get; init; }

    /// <summary>The name of the job that runs once with the branches' outputs.</summary>
    public required string MergeJobName { get; init; }

    /// <summary>The branch jobs, in the order of the payloads.</summary>
    public IReadOnlyList<JobId> Branches { get; init; } = [];

    /// <summary>The branches that did not succeed (dead-lettered, cancelled, expired or deleted).</summary>
    public IReadOnlyList<JobId> FailedBranches { get; init; } = [];

    /// <summary>The merge job, once enqueued; null until then, and forever when the fan-out failed.</summary>
    public JobId? MergeJobId { get; init; }
}

/// <summary>Splits work into parallel jobs, then runs one merge job with their outputs. Built by <see cref="FanOutScheduler.FanOut{TJob}(IEnumerable{object})"/>.</summary>
public sealed class FanOut
{
    private readonly FanOutScheduler _scheduler;
    private readonly JobDefinition _branch;
    private readonly IReadOnlyList<object> _payloads;
    private readonly Func<object, int, FanOutBranchOptions?>? _options;
    private JobDefinition? _merge;
    private FanInPolicy _policy;

    internal FanOut(FanOutScheduler scheduler, JobDefinition branch, IReadOnlyList<object> payloads, Func<object, int, FanOutBranchOptions?>? options = null)
    {
        _options = options;
        _scheduler = scheduler;
        _branch = branch;
        _payloads = payloads;
    }

    /// <summary>The job that runs once with the branches' outputs (an array, in the order of the payloads), according to <paramref name="policy"/>.</summary>
    public FanOut FanIn<TJob>(FanInPolicy policy = FanInPolicy.AllMustSucceed) where TJob : class
    {
        _merge = _scheduler.Scheduler.Registry.Get<TJob>();
        _policy = policy;
        return this;
    }

    /// <summary>Stores every branch, all together or none (one atomic batch), and returns the fan-out's id, for <see cref="FanOutScheduler.GetAsync"/>.</summary>
    public Task<Guid> EnqueueAsync(CancellationToken cancellationToken = default)
        => _scheduler.EnqueueAsync(_branch, _payloads, _merge ?? throw new InvalidOperationException("Call FanIn<TJob>() before EnqueueAsync."), _policy, _options, cancellationToken);
}

/// <summary>
/// Starts fan-outs and reads their state. Registered as a scoped service by <see cref="FanOutExtensions.AddFanOut"/>.
/// </summary>
public sealed class FanOutScheduler
{
    private readonly IJobStorage _storage;
    private readonly TimeProvider _clock;

    internal FanOutScheduler(IJobScheduler jobs, IJobStorage storage, TimeProvider clock)
        => (Jobs, _storage, _clock) = (jobs, storage, clock);

    internal const string FanInJobName = "cronlyn-fan-in";
    private const string Scope = "cronlyn:fan-out";
    private const string KeyPrefix = "cronlyn-fan-out:";
    private const string MemberScope = "cronlyn:fan-out-member";
    internal const string MemberTag = "cronlyn.fan-out";

    internal IJobScheduler Jobs { get; }

    internal Engine.JobScheduler Scheduler => (Engine.JobScheduler)Jobs;

    /// <summary>Starts a fan-out: one <typeparamref name="TJob"/> per payload, run in parallel. Finish it with <see cref="FanOut.FanIn{TJob}"/>.</summary>
    public FanOut FanOut<TJob>(IEnumerable<object> payloads) where TJob : class
        => new(this, Scheduler.Registry.Get<TJob>(), [.. payloads]);

    /// <summary>
    /// Starts a fan-out whose branches carry their own key and tags: <paramref name="branch"/> gets each payload and its index and returns the
    /// branch's options (null keeps the defaults). A branch whose key names an existing job reuses it. Finish it with <see cref="FanOut.FanIn{TJob}"/>.
    /// </summary>
    public FanOut FanOut<TJob>(IEnumerable<object> payloads, Func<object, int, FanOutBranchOptions?> branch) where TJob : class
        => new(this, Scheduler.Registry.Get<TJob>(), [.. payloads], branch ?? throw new ArgumentNullException(nameof(branch)));

    /// <summary>The state of fan-out <paramref name="id"/>, or null when there is none (or its branches are still being enqueued).</summary>
    public async Task<FanOutStatus?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var json = await _storage.GetValueAsync(Scope, id.ToString("N"), cancellationToken);
        return json is null ? null : JsonSerializer.Deserialize(json, FanOutJsonContext.Default.FanOutStatus);
    }

    internal async Task<Guid> EnqueueAsync(JobDefinition branch, IReadOnlyList<object> payloads, JobDefinition merge, FanInPolicy policy, Func<object, int, FanOutBranchOptions?>? options, CancellationToken cancellationToken)
    {
        if (Scheduler.Registry.Find(FanInJobName) is null)
        {
            throw new InvalidOperationException("Fan-out needs its fan-in support: call cronlyn.AddFanOut() in AddCronlyn.");
        }

        var id = Guid.CreateVersion7(_clock.GetUtcNow());
        var member = new Dictionary<string, string>(StringComparer.Ordinal) { [MemberTag] = id.ToString("N") };
        var keys = new Dictionary<string, int>(StringComparer.Ordinal);
        var batch = new List<(JobDefinition, string?, EnqueueOptions?)>(payloads.Count);
        for (var i = 0; i < payloads.Count; i++)
        {
            var chosen = options?.Invoke(payloads[i], i);
            var key = chosen?.IdempotencyKey;
            if (key is not null)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    throw Refused($"branches[{i}]: the idempotency key is empty", "Give the branch a key, or return null to keep the default.");
                }

                if (key.StartsWith("cronlyn-", StringComparison.Ordinal))
                {
                    throw Refused($"branches[{i}]: idempotency keys starting with cronlyn- are reserved", "Choose a key that does not start with cronlyn-.");
                }

                if (!keys.TryAdd(key, i))
                {
                    throw Refused($"branches[{i}]: the idempotency key {key} is already used by branches[{keys[key]}]", "Give each branch its own key.");
                }
            }

            try
            {
                JobTags.Validate(branch.Name, chosen?.Tags);
            }
            catch (CronlynException e)
            {
                throw new CronlynException(e.Code, $"branches[{i}]: {e.Message}", e.Fix, e);
            }

            batch.Add((branch, branch.SerializePayload(payloads[i]), new EnqueueOptions
            {
                IdempotencyKey = key ?? $"{KeyPrefix}{id:N}:{i}",
                Tags = chosen?.Tags,
                ReservedTags = member,
            }));
        }

        var results = await Scheduler.EnqueueBatchAsync(batch, cancellationToken);
        var branches = results.Select(r => r.Id).ToList();

        // A reused job carries no tag of this fan-out: its membership is recorded, so its middleware finds the fan-out.
        foreach (var reused in results.Where(r => !r.Created))
        {
            await AddMemberAsync(reused.Id, id, cancellationToken);
        }

        await SaveAsync(new FanOutStatus { Id = id, State = FanOutState.Running, Policy = policy, MergeJobName = merge.Name, Branches = branches }, cancellationToken);
        if (results.Any(r => !r.Created))
        {
            // Reused branches may all be final already, and none of them will ask for a check.
            await FanInJob.EnqueueCheckAsync(Jobs, new FanInCheck(id, null, 0, 0));
        }

        await FanInJob.WatchAsync(Jobs, id, _clock.GetUtcNow());
        return id;
    }

    /// <summary>
    /// Cancels a running fan-out: it becomes <see cref="FanOutState.Cancelled"/>, so the merge job never runs; then each branch is cancelled as
    /// <see cref="IJobScheduler.CancelAsync"/> does (a waiting branch at once, a running one through its cancellation token). Returns false, and
    /// changes nothing, when the fan-out does not exist or is no longer running.
    /// </summary>
    public async Task<bool> CancelAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (await GetAsync(id, cancellationToken) is not { State: FanOutState.Running } status)
        {
            return false;
        }

        // ponytail: a fan-in check already past its state read when this lands can still enqueue the merge job; a compare-and-set on the status closes it.
        await SaveAsync(status with { State = FanOutState.Cancelled }, cancellationToken);

        // Waiting branches first: a running branch that stops frees a worker, which would otherwise claim a branch not cancelled yet.
        var running = new List<JobId>();
        foreach (var branch in status.Branches)
        {
            if ((await Jobs.GetJobAsync(branch, cancellationToken))?.State == JobState.Running)
            {
                running.Add(branch);
            }
            else
            {
                await Jobs.CancelAsync(branch, cancellationToken);
            }
        }

        foreach (var branch in running)
        {
            await Jobs.CancelAsync(branch, cancellationToken);
        }

        return true;
    }

    private static CronlynException Refused(string message, string fix) => new(CronlynErrorCodes.InvalidRequest, message, fix);

    // ponytail: read-modify-write, so two fan-outs reusing one job at the same instant can lose a membership; the once-a-minute watch still settles the loser.
    private async Task AddMemberAsync(JobId job, Guid fanOutId, CancellationToken cancellationToken)
    {
        var key = job.ToString();
        var ids = (await _storage.GetValueAsync(MemberScope, key, cancellationToken))?.Split(',') ?? [];
        await _storage.SetValueAsync(MemberScope, key, string.Join(',', ids.Append(fanOutId.ToString("N"))), _clock.GetUtcNow().AddDays(30), cancellationToken);
    }

    /// <summary>The fan-outs a job belongs to: the reserved tag it was created with, the memberships recorded when a fan-out reused it, or the default key of a branch enqueued before tags existed.</summary>
    internal static async Task<IReadOnlyList<Guid>> FanOutsOfAsync(IJobStorage storage, JobExecution? job, CancellationToken cancellationToken = default)
    {
        if (job is null)
        {
            return [];
        }

        var ids = new List<Guid>();
        if (job.Tags.TryGetValue(MemberTag, out var tagged) && Guid.TryParseExact(tagged, "N", out var fromTag))
        {
            ids.Add(fromTag);
        }
        else if (job.IdempotencyKey is { } key && key.Length >= KeyPrefix.Length + 32 && key.StartsWith(KeyPrefix, StringComparison.Ordinal) && Guid.TryParse(key.AsSpan(KeyPrefix.Length, 32), out var fromKey))
        {
            ids.Add(fromKey);
        }

        if (await storage.GetValueAsync(MemberScope, job.Id.ToString(), cancellationToken) is { } recorded)
        {
            ids.AddRange(recorded.Split(',').Select(r => Guid.TryParseExact(r, "N", out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).Except(ids));
        }

        return ids;
    }

    internal static string MergeKey(Guid id) => $"{KeyPrefix}{id:N}:merge";

    /// <summary>One watch check per fan-out and <paramref name="interval"/>: whoever asks during the same interval gets the same check.</summary>
    internal static string WatchKey(Guid id, DateTimeOffset at, TimeSpan interval) => $"{KeyPrefix}{id:N}:watch:{at.UtcTicks / interval.Ticks}";

    internal Task SaveAsync(FanOutStatus status, CancellationToken cancellationToken)
        => _storage.SetValueAsync(Scope, status.Id.ToString("N"), JsonSerializer.Serialize(status, FanOutJsonContext.Default.FanOutStatus), status.State == FanOutState.Running ? null : _clock.GetUtcNow(), cancellationToken);
}

/// <summary>Registers fan-out/fan-in on <see cref="CronlynBuilder"/>.</summary>
public static class FanOutExtensions
{
    /// <summary>
    /// Enables fan-out/fan-in: registers <see cref="FanOutScheduler"/>, the internal <c>cronlyn-fan-in</c> job and a middleware that, after each
    /// execution of a branch, checks whether the fan-in condition is met. Opt-in because the middleware reads the job from storage after every execution.
    /// </summary>
    public static CronlynBuilder AddFanOut(this CronlynBuilder cronlyn)
    {
        if (cronlyn.Jobs.Any(j => j.Name == FanOutScheduler.FanInJobName))
        {
            return cronlyn;
        }

        cronlyn.Services.TryAddScoped(services => new FanOutScheduler(
            services.GetRequiredService<IJobScheduler>(), services.GetRequiredService<IJobStorage>(), services.GetRequiredService<TimeProvider>()));
        cronlyn.AddJob<FanInJob, FanInCheck>(FanOutScheduler.FanInJobName, FanOutJsonContext.Default.FanInCheck);
        return cronlyn.UseMiddleware<FanOutMiddleware>();
    }
}

/// <summary>After each execution of a fan-out branch (marked by a reserved tag or a recorded membership), enqueues a fan-in check.</summary>
internal sealed class FanOutMiddleware(IJobStorage storage, IJobScheduler jobs) : IJobMiddleware
{
    public async Task InvokeAsync(JobContext context, JobDelegate next)
    {
        try
        {
            await next(context);
        }
        finally
        {
            if (context.JobName != FanOutScheduler.FanInJobName)
            {
                foreach (var id in await FanOutScheduler.FanOutsOfAsync(storage, await storage.GetJobAsync(context.JobId)))
                {
                    await FanInJob.EnqueueCheckAsync(jobs, new FanInCheck(id, context.JobId, context.Attempt, 0));
                }
            }
        }
    }
}

// Trigger: the branch whose execution asked for this check; its outcome may not be stored yet.
internal sealed record FanInCheck(Guid FanOutId, JobId? Trigger, int TriggerAttempt, int Tries);

/// <summary>Checks a fan-out's branches; once all are final, fails the fan-out or enqueues the merge job once (idempotency key).</summary>
internal sealed class FanInJob(IJobStorage storage, IJobScheduler jobs, FanOutScheduler fanOuts, TimeProvider clock) : IJob<FanInCheck>
{
    // ponytail: bridges the gap between a branch's middleware and the engine storing its outcome by re-checking with a doubling delay, at most 8 times.
    private static readonly TimeSpan RecheckDelay = TimeSpan.FromSeconds(1);

    // ponytail: a running fan-out is polled once a minute; hooks on expiry, cancel, delete and payload failure if a minute of latency matters.
    private static readonly TimeSpan WatchInterval = TimeSpan.FromMinutes(1);
    private const int MaxTries = 8;

    public async Task ExecuteAsync(FanInCheck check, JobContext context, CancellationToken cancellationToken)
    {
        var status = await fanOuts.GetAsync(check.FanOutId, cancellationToken);
        if (status is null)
        {
            // The branches are still being enqueued.
            await RecheckAsync(check, cancellationToken);
            return;
        }

        if (status.State != FanOutState.Running)
        {
            return;
        }

        if (check.Trigger is { } trigger && await storage.GetJobAsync(trigger, cancellationToken) is { State: JobState.Running } running
            && running.Attempt == check.TriggerAttempt)
        {
            await RecheckAsync(check, cancellationToken);
            return;
        }

        var found = (await storage.GetJobsAsync(status.Branches, cancellationToken)).ToDictionary(j => j.Id);
        var branches = status.Branches.Select(found.GetValueOrDefault).ToList();
        if (branches.Any(b => b is { State: JobState.Scheduled or JobState.Enqueued or JobState.Running }))
        {
            // A later branch execution asks again; the watch asks in a minute, for a branch that ends without one.
            await WatchAsync(jobs, status.Id, clock.GetUtcNow());
            return;
        }

        var failed = status.Branches.Where((_, i) => branches[i]?.State != JobState.Succeeded).ToList();
        if (status.Policy == FanInPolicy.AllMustSucceed && failed.Count > 0)
        {
            await fanOuts.SaveAsync(status with { State = FanOutState.Failed, FailedBranches = failed }, cancellationToken);
            return;
        }

        var outputs = $"[{string.Join(",", branches.Select(b => b?.State == JobState.Succeeded ? b.Result ?? "null" : "null"))}]";
        var mergeId = await jobs.EnqueueAsync(
            status.MergeJobName, JsonElement.Parse(outputs), new EnqueueOptions { IdempotencyKey = FanOutScheduler.MergeKey(status.Id) }, cancellationToken);
        await fanOuts.SaveAsync(status with { State = FanOutState.Succeeded, FailedBranches = failed, MergeJobId = mergeId }, cancellationToken);
    }

    internal static Task EnqueueCheckAsync(IJobScheduler jobs, FanInCheck check, DateTimeOffset? at = null, string? idempotencyKey = null)
    {
        var payload = JsonSerializer.SerializeToElement(check, FanOutJsonContext.Default.FanInCheck);
        var options = idempotencyKey is null ? null : new EnqueueOptions { IdempotencyKey = idempotencyKey };
        return at is { } runAt
            ? jobs.ScheduleAsync(FanOutScheduler.FanInJobName, payload, runAt, options)
            : jobs.EnqueueAsync(FanOutScheduler.FanInJobName, payload, options);
    }

    /// <summary>
    /// Checks the fan-out again a minute from <paramref name="now"/>, once per minute however many ask. A branch can end without an
    /// execution of its own, so without the middleware's check: expired, cancelled or deleted while it waits, or dead-lettered before it
    /// starts (a payload with no migration path). The watch settles the fan-out then; it stops once the fan-out is no longer running.
    /// </summary>
    internal static Task WatchAsync(IJobScheduler jobs, Guid fanOutId, DateTimeOffset now)
    {
        var at = now + WatchInterval;
        return EnqueueCheckAsync(jobs, new FanInCheck(fanOutId, null, 0, 0), at, FanOutScheduler.WatchKey(fanOutId, at, WatchInterval));
    }

    /// <summary>Checks again after 1 s, then 2, 4, 8, 16 and 32 s: about two minutes in 8 checks, where the gap is usually closed by the first.</summary>
    private Task RecheckAsync(FanInCheck check, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return check.Tries >= MaxTries
            ? Task.CompletedTask
            : EnqueueCheckAsync(jobs, check with { Tries = check.Tries + 1 }, clock.GetUtcNow() + RecheckDelay * (1 << Math.Min(check.Tries, 5)));
    }
}

[JsonSerializable(typeof(FanOutStatus))]
[JsonSerializable(typeof(FanInCheck))]
[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
internal sealed partial class FanOutJsonContext : JsonSerializerContext;
