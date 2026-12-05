using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Engine;

/// <summary>The type of an alert channel, which picks the body it is posted.</summary>
internal enum AlertChannelType
{
    Slack,
    Teams,
    Webhook,
}

/// <summary>A registered alert channel. Its URL and signing secret are secrets: never logged, stored or shown.</summary>
internal sealed record AlertChannel(string Name, AlertChannelType Type, Uri Url, string? SigningSecret)
{
    /// <summary>The name only: a record's generated text would print the URL and the secret.</summary>
    public override string ToString() => Name;
}

/// <summary>A message to post: an incident that opened or recovered, or a test.</summary>
internal sealed record AlertMessage(
    string Event, string IncidentId, HealthItemKind? Kind, string? JobName, JobId? JobId, DateTimeOffset? OpenedAt, DateTimeOffset? RecoveredAt, string Text);

/// <summary>Creates the HTTP handler alerts are posted through; the specs replace it with a fake endpoint.</summary>
internal class AlertTransport
{
    /// <summary>Never follows a redirect, and never sends trace headers to a chat service.</summary>
    public virtual HttpMessageHandler CreateHandler() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ActivityHeadersPropagator = null,
    };
}

/// <summary>Posts alert messages, with a 10-second timeout on <see cref="TimeProvider"/>, and retries refused posts every 2 minutes for 1 hour.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "A singleton that lives as long as the host; its HttpClient is shared for the process lifetime, as HttpClient is meant to be.")]
internal sealed partial class AlertSender(AlertTransport transport, CronlynBuilder options, TimeProvider timeProvider, ILogger<AlertSender> logger)
{
    internal static readonly TimeSpan PostTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan RetryFor = TimeSpan.FromHours(1);

    private readonly Lazy<HttpClient> _client = new(() => new HttpClient(transport.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan });
    private readonly ConcurrentDictionary<Guid, DateTimeOffset?> _deliveries = new(); // value: the next retry while waiting for it, null while posting
    private int _delivered; // counted when a delivery ends, so a test can wait for the posts in flight

    /// <summary>The earliest retry a delivery waits for, so a test clock can be advanced to it.</summary>
    internal DateTimeOffset? NextRetryAt => _deliveries.Values.Where(v => v > timeProvider.GetUtcNow()).Min();

    /// <summary>True while a post is being made or a retry is due (not waiting for a later retry).</summary>
    internal bool IsPosting => _deliveries.Values.Any(v => v is null || v <= timeProvider.GetUtcNow());

    internal int Delivered => Volatile.Read(ref _delivered);

    /// <summary>Delivers a message in the background: posted now, then retried by this node until it succeeds or an hour passes.</summary>
    internal void Deliver(AlertChannel channel, AlertMessage message)
    {
        var id = Guid.NewGuid();
        _deliveries[id] = null;
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(() => DeliverAsync(id, channel, message));
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A delivery runs in the background: whatever fails is logged, and the next retry tries again.")]
    private async Task DeliverAsync(Guid id, AlertChannel channel, AlertMessage message)
    {
        var giveUpAt = timeProvider.GetUtcNow() + RetryFor;
        try
        {
            while (true)
            {
                try
                {
                    await PostAsync(channel, message, CancellationToken.None);
                    return;
                }
                catch (Exception exception)
                {
                    LogNotSent(logger, channel.Name, exception.Data[StatusKey] as int?, exception.Message);
                }

                if (timeProvider.GetUtcNow() + RetryInterval > giveUpAt)
                {
                    LogDropped(logger, channel.Name, message.IncidentId);
                    return;
                }

                // Arm the timer before publishing when it is due, from a clock read taken after it: a clock that moves in between makes the
                // published time later than the timer, never earlier, so moving a test clock to it always fires the retry. Until this line the
                // entry is still null (IsPosting), so a test clock that waits for idle before moving never moves inside that window.
                var retry = Task.Delay(RetryInterval, timeProvider);
                _deliveries[id] = timeProvider.GetUtcNow() + RetryInterval;
                await retry;
                _deliveries[id] = null;
            }
        }
        finally
        {
            Interlocked.Increment(ref _delivered);
            _deliveries.TryRemove(id, out _);
        }
    }

    /// <summary>Posts once; throws <c>CRN-ALERT-FAILED</c> when the channel refuses or does not answer. The exception never holds the URL.</summary>
    internal async Task PostAsync(AlertChannel channel, AlertMessage message, CancellationToken cancellationToken)
    {
        var body = Body(channel, message);
        using var request = new HttpRequestMessage(HttpMethod.Post, channel.Url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (channel.SigningSecret is { } secret)
        {
            request.Headers.Add("X-Cronlyn-Signature", "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))));
        }

        var tags = new TagList { { CronlynTelemetry.AlertChannelTag, channel.Name } };
        using var timeout = new CancellationTokenSource(PostTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        // .NET's HTTP client span records the URL's path, where Slack and Teams keep their secret. The post runs under a parent that is not
        // recorded, so parent-based samplers (OpenTelemetry's default) drop that span.
        // ponytail: an always-on sampler for System.Net.Http would still record it (documented); a raw HTTP client is the upgrade path.
        var previous = Activity.Current;
        using var unrecorded = new Activity("Cronlyn.AlertPost");
        unrecorded.SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None);
        unrecorded.Start();
        try
        {
            using var response = await _client.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                CronlynTelemetry.AlertsFailedCounter.Add(1, tags);
                throw Failed(channel.Name, (int)response.StatusCode, $"The alert channel '{channel.Name}' answered HTTP {(int)response.StatusCode}.");
            }

            CronlynTelemetry.AlertsSentCounter.Add(1, tags);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            CronlynTelemetry.AlertsFailedCounter.Add(1, tags);
            throw Failed(channel.Name, null, $"The alert channel '{channel.Name}' got no answer within {PostTimeout.TotalSeconds:0} seconds.");
        }
        catch (HttpRequestException exception)
        {
            CronlynTelemetry.AlertsFailedCounter.Add(1, tags);
            // HttpRequestException messages can name the host and path: only the error kind is kept.
            throw Failed(channel.Name, null, $"The alert channel '{channel.Name}' could not be reached ({exception.HttpRequestError}).");
        }
        finally
        {
            unrecorded.Stop();
            Activity.Current = previous;
        }
    }

    internal string Body(AlertChannel channel, AlertMessage message)
    {
        var url = JobUrl(message.JobName);
        var text = url is null ? message.Text : $"{message.Text} {url}";
        return channel.Type switch
        {
            AlertChannelType.Slack => new JsonObject { ["text"] = text }.ToJsonString(),
            AlertChannelType.Teams => new JsonObject
            {
                ["type"] = "message",
                ["attachments"] = new JsonArray(new JsonObject
                {
                    ["contentType"] = "application/vnd.microsoft.card.adaptive",
                    ["content"] = new JsonObject
                    {
                        ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
                        ["type"] = "AdaptiveCard",
                        ["version"] = "1.4",
                        ["body"] = new JsonArray(new JsonObject { ["type"] = "TextBlock", ["text"] = text, ["wrap"] = true }),
                    },
                }),
            }.ToJsonString(),
            _ => new JsonObject
            {
                ["event"] = message.Event,
                ["incidentId"] = message.IncidentId,
                ["kind"] = message.Kind?.ToString(),
                ["jobName"] = message.JobName,
                ["jobId"] = message.JobId?.ToString(),
                ["openedAt"] = Format(message.OpenedAt),
                ["recoveredAt"] = Format(message.RecoveredAt),
                ["message"] = message.Text,
                ["url"] = url,
                ["sentAt"] = Format(timeProvider.GetUtcNow()),
            }.ToJsonString(),
        };
    }

    private string? JobUrl(string? jobName)
        => jobName is null || options.Alerts.DashboardUrl is not { } root ? null : $"{root.ToString().TrimEnd('/')}/jobs/{Uri.EscapeDataString(jobName)}";

    internal const string StatusKey = "cronlyn.http.status";

    /// <summary>A post the channel refused or did not answer: <c>CRN-ALERT-FAILED</c>, the HTTP status (if any) in its data.</summary>
    private static CronlynException Failed(string channel, int? status, string message)
        => new(CronlynErrorCodes.AlertFailed, message, $"Check the webhook of '{channel}' in your configuration, then send a test alert.") { Data = { [StatusKey] = status } };

    private static string? Format(DateTimeOffset? at) => at?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    [LoggerMessage(EventName = "AlertNotSent", Level = LogLevel.Warning, Message = "The alert channel {Channel} refused a message (HTTP {Status}): {Reason} Cronlyn retries every 2 minutes for 1 hour.")]
    private static partial void LogNotSent(ILogger logger, string channel, int? status, string reason);

    [LoggerMessage(EventName = "AlertDropped", Level = LogLevel.Error, Message = "The alert channel {Channel} refused the message of incident {IncidentId} for 1 hour; it is dropped.")]
    private static partial void LogDropped(ILogger logger, string channel, string incidentId);
}
