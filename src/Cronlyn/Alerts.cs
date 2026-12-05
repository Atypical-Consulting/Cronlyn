using System.Text.Json.Nodes;
using Cronlyn.Engine;
using Cronlyn.Storage;

namespace Cronlyn;

/// <summary>Registers the alert channels, in <see cref="CronlynBuilder.AddAlerts"/>.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1054:URI-like parameters should not be strings", Justification = "Webhook URLs come from configuration as strings; each is parsed and checked (HTTPS) at registration.")]
public sealed class CronlynAlertsBuilder
{
    private readonly List<AlertChannel> _channels = [];

    internal CronlynAlertsBuilder()
    {
    }

    internal IReadOnlyList<AlertChannel> Channels => _channels;

    /// <summary>The channels of the jobs that do not set <see cref="JobBuilder.AlertChannels"/>. None by default.</summary>
    public IReadOnlyList<string> DefaultChannels { get; set; } = [];

    /// <summary>The dashboard's public address, for example <c>https://ops.example.com/cronlyn</c>: each message links the job's page. None by default.</summary>
    public Uri? DashboardUrl { get; set; }

    /// <summary>Adds a Slack channel, posted to through a Slack incoming webhook.</summary>
    /// <param name="name">The channel's name, which jobs refer to.</param>
    /// <param name="webhookUrl">The incoming webhook URL, a secret: HTTPS only (<c>http://</c> for loopback only).</param>
    /// <returns>This builder.</returns>
    public CronlynAlertsBuilder AddSlack(string name, string webhookUrl) => Add(name, AlertChannelType.Slack, webhookUrl, null);

    /// <summary>Adds a Microsoft Teams channel, posted to through a Teams Workflows webhook, as an Adaptive Card.</summary>
    /// <param name="name">The channel's name, which jobs refer to.</param>
    /// <param name="webhookUrl">The Workflows webhook URL, a secret: HTTPS only (<c>http://</c> for loopback only).</param>
    /// <returns>This builder.</returns>
    public CronlynAlertsBuilder AddTeams(string name, string webhookUrl) => Add(name, AlertChannelType.Teams, webhookUrl, null);

    /// <summary>Adds a webhook channel, posted a JSON body, signed with <c>X-Cronlyn-Signature</c> when a signing secret is set.</summary>
    /// <param name="name">The channel's name, which jobs refer to.</param>
    /// <param name="url">The endpoint: HTTPS only (<c>http://</c> for loopback only).</param>
    /// <param name="signingSecret">The HMAC-SHA256 key of the signature header; null for no signature.</param>
    /// <returns>This builder.</returns>
    public CronlynAlertsBuilder AddWebhook(string name, string url, string? signingSecret = null) => Add(name, AlertChannelType.Webhook, url, signingSecret);

    private CronlynAlertsBuilder Add(string name, AlertChannelType type, string url, string? secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (_channels.Any(c => c.Name == name))
        {
            throw new CronlynException(CronlynErrorCodes.InvalidRequest, $"The alert channel '{name}' is registered twice.", "Give each channel its own name.");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            // The URL is a secret: the message names the channel only.
            throw new CronlynException(
                CronlynErrorCodes.InvalidRequest,
                $"The webhook of '{name}' must use HTTPS (http:// is accepted for localhost and loopback addresses only).",
                "Use the https:// URL your chat or endpoint gave you, read from configuration or a secret store.");
        }

        _channels.Add(new AlertChannel(name, type, uri, secret));
        return this;
    }
}

/// <summary>Sends test alerts to the registered channels.</summary>
public sealed class AlertService
{
    private readonly CronlynBuilder _options;
    private readonly AlertSender _sender;
    private readonly IJobStorage _storage;
    private readonly TimeProvider _timeProvider;
    private readonly CronlynActor _actor;

    internal AlertService(CronlynBuilder options, AlertSender sender, IJobStorage storage, TimeProvider timeProvider, CronlynActor actor)
    {
        _options = options;
        _sender = sender;
        _storage = storage;
        _timeProvider = timeProvider;
        _actor = actor;
    }

    /// <summary>Posts a test message to a channel at once, and records it in the audit log as <c>send-test-alert</c>.</summary>
    /// <param name="channel">The channel's name.</param>
    /// <param name="cancellationToken">Cancels the post.</param>
    /// <returns>A task that completes once the channel accepted the message.</returns>
    /// <exception cref="CronlynException">
    /// <c>CRN-ALERT-FAILED</c> when the channel refuses the message or gives no answer within 10 seconds; <c>CRN-INVALID-REQUEST</c> for a
    /// channel that was never registered.
    /// </exception>
    public async Task SendTestAsync(string channel, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        var target = _options.Alerts.Channels.FirstOrDefault(c => c.Name == channel) ?? throw new CronlynException(
            CronlynErrorCodes.InvalidRequest,
            $"No alert channel is named '{channel}'.",
            $"Use one of the registered channels: {string.Join(", ", _options.Alerts.Channels.Select(c => c.Name))}.");
        var now = _timeProvider.GetUtcNow();
        var message = new AlertMessage("test", "test", null, null, null, now, null, "This is a test alert from Cronlyn: the channel works.");
        string? failure = null;
        try
        {
            await _sender.PostAsync(target, message, cancellationToken);
        }
        catch (CronlynException exception)
        {
            failure = exception.Message;
            throw;
        }
        finally
        {
            await _storage.AppendAuditAsync(new AuditEntry
            {
                Timestamp = now,
                Actor = _actor.Name,
                Source = _actor.Source,
                Action = "send-test-alert",
                Target = channel,
                Arguments = new JsonObject { ["channel"] = channel }.ToJsonString(),
                Result = failure ?? "sent",
                Succeeded = failure is null,
            }, CancellationToken.None);
        }
    }
}
