using System.Globalization;
using Cronlyn.Storage;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Engine;

/// <summary>
/// The executions that reached each final state per UTC minute, hour and day, and the attempts running each minute, shared by every node:
/// counted in memory where the state changes, written as storage counters at each engine cycle, read by <see cref="IJobScheduler.GetThroughputAsync"/>.
/// </summary>
internal sealed partial class Throughput(SecretRedactor redactor, ILogger<Throughput> logger)
{
    private const string RunningSeries = "Running";
    private static readonly string[] States = [nameof(JobState.Succeeded), nameof(JobState.Skipped), nameof(JobState.Expired), nameof(JobState.Cancelled), nameof(JobState.DeadLettered)];
    private static readonly string[] MinuteSeries = [.. States, RunningSeries];

    private static readonly Granularity Minute = new('m', TimeSpan.FromMinutes(1), 60, TimeSpan.FromHours(2), "yyyyMMddHHmm");
    private static readonly Granularity Hour = new('h', TimeSpan.FromHours(1), 24, TimeSpan.FromDays(2), "yyyyMMddHH");
    private static readonly Granularity Day = new('d', TimeSpan.FromDays(1), 7, TimeSpan.FromDays(8), "yyyyMMdd");
    private static readonly Granularity[] All = [Minute, Hour, Day];
    private static readonly Granularity[] MinuteOnly = [Minute];

    /// <summary>A bucket that ended longer ago than this no longer changes: every node writes within a cycle, and a refused write is dropped.</summary>
    private static readonly TimeSpan ClosedAfter = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DropLogInterval = TimeSpan.FromMinutes(1);

    private readonly Lock _gate = new();
    private Dictionary<(string Series, DateTimeOffset Minute), long> _pending = [];
    private readonly Dictionary<(char Granularity, DateTimeOffset Start), long[]> _closed = [];
    private DateTimeOffset _sampledMinute = DateTimeOffset.MinValue;
    private long _dropped;
    private DateTimeOffset _lastDropLog = DateTimeOffset.MinValue;

    /// <summary>Counts executions that reached the final <paramref name="state"/> at <paramref name="at"/>; written at the next <see cref="FlushAsync"/>.</summary>
    public void Count(JobState state, DateTimeOffset at, long delta = 1) => Add(state.ToString(), at, delta);

    /// <summary>
    /// Counts, at the job's creation time, a job the storage just created already <see cref="JobState.Skipped"/> (a skipped occurrence) and the
    /// waiting jobs its insert cancelled (<see cref="OverlapPolicy.CancelPrevious"/>).
    /// </summary>
    public void CountCreated(NewJob job, EnqueueResult result)
    {
        if (result.Created && job.State == JobState.Skipped)
        {
            Count(JobState.Skipped, job.CreatedAt);
        }

        if (result.Cancelled > 0)
        {
            Count(JobState.Cancelled, job.CreatedAt, result.Cancelled);
        }
    }

    /// <summary>At the first call in each UTC minute, adds the attempts this node runs to that minute's Running count. Called by the engine cycle only.</summary>
    public void SampleRunning(DateTimeOffset now, int running)
    {
        var minute = Truncate(now, Minute.Size);
        if (minute == _sampledMinute)
        {
            return;
        }

        _sampledMinute = minute;
        if (running > 0)
        {
            Add(RunningSeries, minute, running);
        }
    }

    /// <summary>Writes the counts added since the last flush as minute, hour and day counters. A storage failure drops them and logs <c>ThroughputCountsDropped</c>.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Counts are dropped whatever the storage throws; the job outcomes they count are already recorded.")]
    public async Task FlushAsync(IJobStorage storage, DateTimeOffset now, CancellationToken cancellationToken)
    {
        Dictionary<(string Series, DateTimeOffset Minute), long> counts;
        lock (_gate)
        {
            if (_pending.Count == 0)
            {
                return;
            }

            counts = _pending;
            _pending = [];
        }

        var writes = new Dictionary<string, (long Delta, DateTimeOffset ExpiresAt)>(StringComparer.Ordinal);
        foreach (var ((series, minute), count) in counts)
        {
            foreach (var granularity in series == RunningSeries ? MinuteOnly : All)
            {
                var start = Truncate(minute, granularity.Size);
                var key = Key(granularity, start, series);
                writes[key] = (writes.GetValueOrDefault(key).Delta + count, start + granularity.Keep);
            }
        }

        try
        {
            foreach (var (key, (delta, expiresAt)) in writes)
            {
                await storage.IncrementCounterAsync(key, delta, expiresAt, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // ponytail: at most once, and a write that fails halfway may leave part of the counts written; retry with a cap if gaps matter.
            Interlocked.Add(ref _dropped, counts.Where(c => c.Key.Series != RunningSeries).Sum(c => c.Value));
            if (now - _lastDropLog >= DropLogInterval)
            {
                _lastDropLog = now;
                LogDropped(logger, redactor.ForLogs(exception), Interlocked.Exchange(ref _dropped, 0));
            }
        }
    }

    /// <summary>The buckets of <paramref name="range"/> at <paramref name="now"/>, oldest first.</summary>
    public async Task<IReadOnlyList<ThroughputBucket>> ReadAsync(IJobStorage storage, ThroughputRange range, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var granularity = range switch
        {
            ThroughputRange.LastHour => Minute,
            ThroughputRange.LastDay => Hour,
            ThroughputRange.LastWeek => Day,
            _ => throw new ArgumentOutOfRangeException(nameof(range), range, "The range must be LastHour, LastDay or LastWeek."),
        };
        var series = granularity == Minute ? MinuteSeries : States;
        var first = Truncate(now, granularity.Size) - (granularity.Size * (granularity.Count - 1));
        var buckets = new ThroughputBucket[granularity.Count];
        for (var i = 0; i < buckets.Length; i++)
        {
            var start = first + (granularity.Size * i);
            long[]? values;
            lock (_gate)
            {
                _closed.TryGetValue((granularity.Code, start), out values);
            }

            if (values is null)
            {
                // ponytail: one storage read per series and bucket on a first read (360 for LastHour, a SELECT each on EF Core, as adding 0 stores
                // nothing), and closed buckets cached for the life of the process, so counts written more than a minute late (clock skew) are missed;
                // a batch counter read in IJobStorage if the round trips to a distant database or the skew hurt.
                values = new long[series.Length];
                for (var s = 0; s < series.Length; s++)
                {
                    // A counter is read by adding 0, with the expiry its writer uses.
                    values[s] = await storage.IncrementCounterAsync(Key(granularity, start, series[s]), 0, start + granularity.Keep, cancellationToken);
                }

                if (start + granularity.Size + ClosedAfter < now)
                {
                    lock (_gate)
                    {
                        _closed[(granularity.Code, start)] = values;
                    }
                }
            }

            buckets[i] = new ThroughputBucket(start, values[0], values[1], values[2], values[3], values[4], granularity == Minute ? values[5] : null);
        }

        lock (_gate)
        {
            foreach (var stale in _closed.Keys.Where(k => k.Granularity == granularity.Code && k.Start < first).ToList())
            {
                _closed.Remove(stale);
            }
        }

        return buckets;
    }

    private void Add(string series, DateTimeOffset at, long delta)
    {
        var key = (series, Truncate(at, Minute.Size));
        lock (_gate)
        {
            _pending[key] = _pending.GetValueOrDefault(key) + delta;
        }
    }

    private static DateTimeOffset Truncate(DateTimeOffset time, TimeSpan size) => new(time.UtcTicks - (time.UtcTicks % size.Ticks), TimeSpan.Zero);

    private static string Key(Granularity granularity, DateTimeOffset start, string series)
        => $"cronlyn:throughput:{granularity.Code}:{start.ToString(granularity.Format, CultureInfo.InvariantCulture)}:{series}";

    [LoggerMessage(EventName = "ThroughputCountsDropped", Level = LogLevel.Warning, Message = "{Count} throughput counts were dropped: the storage refused the counter writes.")]
    private static partial void LogDropped(ILogger logger, Exception exception, long count);

    private sealed record Granularity(char Code, TimeSpan Size, int Count, TimeSpan Keep, string Format);
}
