using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Cronlyn.Remote;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Api;

/// <summary>
/// The one reader of job changes on this node, shared by every event stream: started by the first stream, stopped with the last. Every
/// <see cref="Interval"/> of <see cref="TimeProvider"/> time it reads the storage from <see cref="Lookback"/> before its previous read, so a
/// change written by a node whose clock lags by up to that much still arrives, and hands each change it has not seen yet to every stream.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "A singleton that lives as long as the host; its loop stops with the last stream.")]
internal sealed partial class JobChangeReader(IServiceScopeFactory scopes, TimeProvider clock, SecretRedactor redactor, ILogger<JobChangeReader> logger)
{
    /// <summary>How often the storage is read.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>How far before the previous read each read starts: the clock skew between nodes that loses no change.</summary>
    internal static readonly TimeSpan Lookback = TimeSpan.FromSeconds(5);

    /// <summary>The most changes one storage read returns; a full page is read again at once from its last change.</summary>
    internal const int PageSize = 1000;

    /// <summary>The most changes waiting for one stream; past that the stream ends, and its client resumes with <c>Last-Event-ID</c>.</summary>
    internal const int StreamCapacity = 10_000;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private readonly List<Subscription> _subscriptions = [];
    private readonly HashSet<JobChangeCursor> _seen = [];
    private DateTimeOffset _since;
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private long _reads;
    private long _lastReadAt;

    /// <summary>How many times this node read the storage changes.</summary>
    internal long Reads => Interlocked.Read(ref _reads);

    /// <summary>When the last read started, once its changes were handed out.</summary>
    internal DateTimeOffset LastReadAt => new(Interlocked.Read(ref _lastReadAt), TimeSpan.Zero);

    /// <summary>The open streams.</summary>
    internal int Streams
    {
        get
        {
            lock (_lock)
            {
                return _subscriptions.Count;
            }
        }
    }

    /// <summary>Adds a stream; the first one reads the changes already stored, to send none of them, and starts the loop.</summary>
    public async Task<Subscription> SubscribeAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_loop is null)
            {
                _since = clock.GetUtcNow() - Lookback;
                await ReadAsync(deliver: false, cancellationToken);
                _stop = new CancellationTokenSource();
                using (ExecutionContext.SuppressFlow())
                {
                    _loop = LoopAsync(_stop.Token); // arms its first wait before the first stream starts
                }
            }

            var subscription = new Subscription(this);
            lock (_lock)
            {
                _subscriptions.Add(subscription);
            }

            return subscription;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task UnsubscribeAsync(Subscription subscription)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            lock (_lock)
            {
                _subscriptions.Remove(subscription);
                if (_subscriptions.Count > 0)
                {
                    return;
                }
            }

            if (_stop is not null && _loop is not null)
            {
                await _stop.CancelAsync();
                await _loop;
                _stop.Dispose();
            }

            (_stop, _loop) = (null, null);
            _seen.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed read is logged and retried a second later; the streams stay open.")]
    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        // One read per Interval on a fixed schedule, whatever a read takes; after a clock jump or a long read, one read now and on from there.
        var next = clock.GetUtcNow();
        try
        {
            while (true)
            {
                next += Interval;
                var wait = next - clock.GetUtcNow();
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, clock, cancellationToken);
                }
                else if (wait < -Interval)
                {
                    next = clock.GetUtcNow();
                }

                try
                {
                    await ReadAsync(deliver: true, cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    LogReadFailed(logger, e);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Reads the changes from <see cref="_since"/>, keeps the ones not seen yet and, when <paramref name="deliver"/>, hands them out.</summary>
    private async Task ReadAsync(bool deliver, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var fresh = new List<JobEvent>();
        await using (var scope = scopes.CreateAsyncScope())
        {
            var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
            var since = _since;
            while (true)
            {
                Interlocked.Increment(ref _reads);
                var page = await storage.ReadChangesAsync(since, PageSize, cancellationToken);
                fresh.AddRange(page.Where(c => _seen.Add(JobChangeCursor.Of(c))));

                // ponytail: more than a page of changes in one instant is cut at the page; a bigger page fixes it if it ever happens.
                if (page.Count < PageSize || page[^1].At <= since)
                {
                    break;
                }

                since = page[^1].At;
            }
        }

        // A change at or after the next start can come back; one before it cannot (millisecond cursors: compare milliseconds).
        _since = now - Lookback;
        var floor = _since.ToUnixTimeMilliseconds();
        _seen.RemoveWhere(c => c.UnixMilliseconds < floor);
        if (deliver && fresh.Count > 0)
        {
            Subscription[] subscriptions;
            lock (_lock)
            {
                subscriptions = [.. _subscriptions];
            }

            foreach (var change in fresh)
            {
                var redacted = change.ExceptionMessage is { } message ? change with { ExceptionMessage = redactor.Redact(message) } : change;
                foreach (var subscription in subscriptions)
                {
                    subscription.Offer(redacted);
                }
            }
        }

        Interlocked.Exchange(ref _lastReadAt, now.UtcTicks);
    }

    [LoggerMessage(EventName = "JobChangeReadFailed", Level = LogLevel.Warning, Message = "Reading the job changes for the event stream failed; retrying in a second.")]
    private static partial void LogReadFailed(ILogger logger, Exception exception);

    /// <summary>One stream's changes, in the order the reader saw them.</summary>
    internal sealed class Subscription(JobChangeReader reader) : IAsyncDisposable
    {
        private readonly Channel<JobEvent> _changes = Channel.CreateBounded<JobEvent>(new BoundedChannelOptions(StreamCapacity) { SingleReader = true });

        public ChannelReader<JobEvent> Changes => _changes.Reader;

        /// <summary>Queues a change; a stream too slow to keep up is ended instead (its client resumes from the storage).</summary>
        public void Offer(JobEvent change)
        {
            if (!_changes.Writer.TryWrite(change))
            {
                _changes.Writer.TryComplete();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _changes.Writer.TryComplete();
            await reader.UnsubscribeAsync(this);
        }
    }
}

/// <summary>
/// <c>GET /v1/events</c>: the job changes of the cluster as Server-Sent Events, filtered like <c>GET /v1/jobs</c> and by the <c>Authorize</c>
/// rules, from now, or after the cursor of <c>Last-Event-ID</c> or <c>?after=</c>; a <c>: ping</c> comment every <see cref="PingInterval"/>.
/// </summary>
internal static class EventStream
{
    /// <summary>How often an idle stream gets a comment line, so proxies keep it open.</summary>
    internal static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);

    public static async Task WriteAsync(HttpContext http, ApiCall call)
    {
        var cancellationToken = http.RequestAborted;
        var after = Cursor(call.String("after") ?? (http.Request.Headers.TryGetValue("Last-Event-ID", out var header) ? header.ToString() : null));
        var accepts = Filter(call, http.User, http.RequestServices.GetRequiredService<CronlynAuthorization>());
        var clock = http.RequestServices.GetRequiredService<TimeProvider>();
        var reader = http.RequestServices.GetRequiredService<JobChangeReader>();

        try
        {
            await using var subscription = await reader.SubscribeAsync(cancellationToken);
            var subscribedAt = clock.GetUtcNow();
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            http.Features.GetRequiredFeature<IHttpResponseBodyFeature>().DisableBuffering();
            await http.Response.StartAsync(cancellationToken);
            await http.Response.Body.FlushAsync(cancellationToken); // the headers leave now, so the client knows the stream is live

            var sent = after is { } cursor
                ? await WriteMissedAsync(http, cursor, accepts, subscribedAt - 2 * JobChangeReader.Lookback, cancellationToken)
                : [];
            var nextPing = subscribedAt + PingInterval;
            Task<bool>? waiting = null;
            while (true)
            {
                waiting ??= subscription.Changes.WaitToReadAsync(cancellationToken).AsTask();
                using var pingCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var untilPing = nextPing - clock.GetUtcNow();
                var ping = Task.Delay(untilPing > TimeSpan.Zero ? untilPing : TimeSpan.Zero, clock, pingCancel.Token);
                var first = await Task.WhenAny(waiting, ping);
                await pingCancel.CancelAsync();
                if (first == ping)
                {
                    nextPing += PingInterval;
                    await http.Response.WriteAsync(": ping\n\n", cancellationToken);
                    await http.Response.Body.FlushAsync(cancellationToken);
                    continue;
                }

                var more = await waiting;
                waiting = null;
                if (!more)
                {
                    return; // too slow to keep up: the client resumes with Last-Event-ID
                }

                while (subscription.Changes.TryRead(out var change))
                {
                    if (accepts(change) && !sent.Contains(JobChangeCursor.Of(change)))
                    {
                        await WriteEventAsync(http, change, cancellationToken);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // the client left
        }
    }

    /// <summary>
    /// Writes the stored changes after <paramref name="after"/>, and returns the ones at or after <paramref name="keepFrom"/>: the reader may
    /// still hand those out, and they must not be sent twice.
    /// </summary>
    private static async Task<HashSet<JobChangeCursor>> WriteMissedAsync(
        HttpContext http, JobChangeCursor after, Func<JobEvent, bool> accepts, DateTimeOffset keepFrom, CancellationToken cancellationToken)
    {
        var sent = new HashSet<JobChangeCursor>();
        var storage = http.RequestServices.GetRequiredService<IJobStorage>();
        var since = after.At;
        while (true)
        {
            var page = await storage.ReadChangesAsync(since, JobChangeReader.PageSize, cancellationToken);
            foreach (var change in page)
            {
                var cursor = JobChangeCursor.Of(change);
                if (cursor <= after)
                {
                    continue;
                }

                after = cursor;
                if (change.At >= keepFrom)
                {
                    sent.Add(cursor);
                }

                if (accepts(change))
                {
                    await WriteEventAsync(http, change.ExceptionMessage is { } message ? change with { ExceptionMessage = http.RequestServices.GetRequiredService<SecretRedactor>().Redact(message) } : change, cancellationToken);
                }
            }

            if (page.Count < JobChangeReader.PageSize || page[^1].At <= since)
            {
                return sent;
            }

            since = page[^1].At;
        }
    }

    private static async Task WriteEventAsync(HttpContext http, JobEvent change, CancellationToken cancellationToken)
    {
        var text = new StringBuilder()
            .Append("id: ").Append(JobChangeCursor.Of(change).Format()).Append('\n')
            .Append("event: job\n")
            .Append("data: ").Append(JsonSerializer.Serialize(change, EventStreamJson.Default.JobEvent)).Append("\n\n")
            .ToString();
        await http.Response.WriteAsync(text, cancellationToken);
        await http.Response.Body.FlushAsync(cancellationToken);
    }

    private static JobChangeCursor? Cursor(string? text) => string.IsNullOrEmpty(text) ? null
        : JobChangeCursor.TryParse(text, out var cursor) ? cursor
        : throw RemoteOperations.Invalid($"'{text}' is not an event id: resume with the id of the last event received, as Last-Event-ID or ?after=.");

    /// <summary>The query's filters, then the <c>Authorize</c> rules for reading each job.</summary>
    private static Func<JobEvent, bool> Filter(ApiCall call, ClaimsPrincipal user, CronlynAuthorization authorization)
    {
        JobId? jobId = call.String("jobId") is { } text
            ? JobId.TryParse(text, out var id) ? id : throw RemoteOperations.Invalid($"'jobId' must be a job id; got '{text}'.")
            : null;
        var (jobName, queue, tenant, tags) = (call.String("jobName"), call.String("queue"), call.String("tenant"), call.Tags());
        return change => (jobId is null || change.JobId == jobId)
            && (jobName is null || change.JobName == jobName)
            && (queue is null || change.Queue == queue)
            && (tenant is null || change.Tenant == tenant)
            && (tags is null || tags.All(t => change.Tags.TryGetValue(t.Key, out var value) && value == t.Value))
            && authorization.RulesAllow(user, CronlynAction.Read, new JobTarget(change.JobName, change.Queue, change.JobId) { Tenant = change.Tenant });
    }
}

/// <summary>Source-generated JSON for the event stream's data (NativeAOT): camelCase names, enums as strings, no null members.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(JobEvent))]
internal sealed partial class EventStreamJson : JsonSerializerContext;
