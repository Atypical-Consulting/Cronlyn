using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Cronlyn.Engine;

namespace Cronlyn;

/// <summary>How the signature of <see cref="WebhookOptions{TPayload}.VerifyHmac"/> is written in its header.</summary>
public enum HmacEncoding
{
    /// <summary>Hexadecimal digits, in either case, as GitHub sends them.</summary>
    Hex,

    /// <summary>Base64, as Shopify sends it.</summary>
    Base64,
}

/// <summary>A webhook request as a verifier or a map sees it: its headers, query string and raw body, with no ASP.NET Core type.</summary>
public sealed class WebhookRequest
{
    private readonly Func<string, string?> _header;
    private readonly Func<string, string?> _query;

    internal WebhookRequest(ReadOnlyMemory<byte> body, Func<string, string?> header, Func<string, string?> query)
    {
        Body = body;
        _header = header;
        _query = query;
    }

    /// <summary>The raw body, as the sender signed it.</summary>
    public ReadOnlyMemory<byte> Body { get; }

    /// <summary>The body parsed as JSON on first use; reading it throws a <see cref="System.Text.Json.JsonException"/> when the body is not JSON.</summary>
    public JsonNode? Json => field ??= JsonNode.Parse(Body.Span);

    /// <summary>The value of the header <paramref name="name"/> (several values joined by commas), or null when the request does not have it.</summary>
    public string? Header(string name) => _header(name);

    /// <summary>The value of the query string parameter <paramref name="name"/>, or null when the request does not have it.</summary>
    public string? Query(string name) => _query(name);
}

/// <summary>The webhook of a job, set in the delegate of <see cref="JobBuilder{TPayload}.RunOnWebhook"/>: exactly one verifier, and optionally a map.</summary>
/// <typeparam name="TPayload">The job's payload type.</typeparam>
public sealed class WebhookOptions<TPayload>
{
    internal WebhookOptions(string name) => Trigger = new WebhookTrigger(name);

    internal WebhookTrigger Trigger { get; }

    /// <summary>The header whose value is the delivery id, used as the job's idempotency key; under Standard Webhooks, <c>webhook-id</c> by default.</summary>
    public string? DeliveryIdHeader
    {
        get => Trigger.DeliveryIdHeader;
        set => Trigger.DeliveryIdHeader = value;
    }

    /// <summary>The largest body accepted, in bytes; a larger one is refused with <c>413</c> before it is read in full. 1 MiB by default.</summary>
    public int MaxBodySize
    {
        get => Trigger.MaxBodySize;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            Trigger.MaxBodySize = value;
        }
    }

    /// <summary>
    /// Verifies the Standard Webhooks headers: a <c>v1,</c> signature of <c>{webhook-id}.{webhook-timestamp}.{body}</c> keyed with
    /// <paramref name="secret"/> (a base64 key, with or without <c>whsec_</c>), and a timestamp less than 5 minutes away from now.
    /// </summary>
    public WebhookOptions<TPayload> VerifyStandardWebhooks(string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        if (!StandardWebhooks.IsValidSecret(secret))
        {
            // The message never echoes the secret.
            throw new CronlynException(
                CronlynErrorCodes.InvalidRequest,
                $"The secret of the webhook '{Trigger.Name}' is not a Standard Webhooks secret.",
                "Pass whsec_ followed by the base64 key the sender gave you.");
        }

        Trigger.StandardWebhooks = true;
        Trigger.SetCheck((request, now) => StandardWebhooks.Verify(secret, request, now));
        return this;
    }

    /// <summary>
    /// Verifies that <paramref name="header"/> holds, after <paramref name="prefix"/>, the HMAC-SHA256 of the raw body keyed with the UTF-8 bytes of
    /// <paramref name="secret"/>, written in <paramref name="encoding"/>.
    /// </summary>
    public WebhookOptions<TPayload> VerifyHmac(string header, string secret, HmacEncoding encoding, string? prefix = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(header);
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var key = Encoding.UTF8.GetBytes(secret);
        Trigger.SetCheck((request, _) => WebhookTrigger.VerifyHmac(key, header, encoding, prefix, request));
        return this;
    }

    /// <summary>Requires an API key with <c>jobs:write</c>, sent as for the HTTP API; the <c>Authorize</c> rules apply to the job.</summary>
    public WebhookOptions<TPayload> RequireApiKey()
    {
        Trigger.RequiresApiKey = true;
        Trigger.SetCheck(null);
        return this;
    }

    /// <summary>Accepts the request when <paramref name="rule"/> returns true, for any scheme the other verifiers do not cover.</summary>
    public WebhookOptions<TPayload> Verify(Func<WebhookRequest, bool> rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        Trigger.SetCheck((request, _) => rule(request) ? null : "the rule given to Verify refused it.");
        return this;
    }

    /// <summary>Builds the payload from the request instead of deserializing the body; returning null ignores the call (<c>200 {"ignored": true}</c>).</summary>
    public WebhookOptions<TPayload> Map(Func<WebhookRequest, TPayload?> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        Trigger.Map = request => map(request);
        return this;
    }
}

/// <summary>The webhook a job runs on, as <see cref="WebhookOptions{TPayload}"/> configured it, read by <c>MapCronlynWebhooks</c>.</summary>
internal sealed class WebhookTrigger(string name)
{
    /// <summary>The largest body accepted by default: 1 MiB.</summary>
    internal const int DefaultMaxBodySize = 1024 * 1024;

    /// <summary>How far a Standard Webhooks timestamp may be from now.</summary>
    internal static readonly TimeSpan TimestampWindow = TimeSpan.FromMinutes(5);

    public string Name { get; } = name;

    /// <summary>How many verifiers were set; the startup check requires exactly one.</summary>
    public int Verifiers { get; private set; }

    /// <summary>Checks a request at a time: null to accept it, else why it is refused.</summary>
    public Func<WebhookRequest, DateTimeOffset, string?>? Check { get; private set; }

    public bool RequiresApiKey { get; set; }

    public bool StandardWebhooks { get; set; }

    public Func<WebhookRequest, object?>? Map { get; set; }

    public string? DeliveryIdHeader { get; set; }

    public int MaxBodySize { get; set; } = DefaultMaxBodySize;

    /// <summary>The header of the delivery id: <see cref="DeliveryIdHeader"/>, else <c>webhook-id</c> under Standard Webhooks.</summary>
    public string? DeliveryId => DeliveryIdHeader ?? (StandardWebhooks ? "webhook-id" : null);

    public void SetCheck(Func<WebhookRequest, DateTimeOffset, string?>? check)
    {
        Verifiers++;
        Check = check;
    }

    /// <summary>
    /// Fails the configuration when a webhook has no verifier or several, or when two jobs share a webhook name. Runs in <c>AddCronlyn</c>, after
    /// the jobs are registered.
    /// </summary>
    internal static void Validate(CronlynBuilder builder)
    {
        var hooks = builder.Jobs.Where(j => j.Options.Webhook is not null).ToList();
        foreach (var job in hooks)
        {
            var hook = job.Options.Webhook!;
            if (hook.Verifiers != 1)
            {
                throw new CronlynException(
                    CronlynErrorCodes.InvalidRequest,
                    $"The webhook '{hook.Name}' of the job '{job.Name}' has {(hook.Verifiers == 0 ? "no verifier" : $"{hook.Verifiers} verifiers")}; it needs exactly one.",
                    "Call one of hook.VerifyStandardWebhooks, hook.VerifyHmac, hook.RequireApiKey or hook.Verify in job.RunOnWebhook.");
            }
        }

        foreach (var shared in hooks.GroupBy(j => j.Options.Webhook!.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            throw new CronlynException(
                CronlynErrorCodes.InvalidRequest,
                $"The webhook '{shared.Key}' is used by the jobs {string.Join(" and ", shared.Select(j => $"'{j.Name}'"))}.",
                "Give each job's webhook its own name.");
        }
    }

    /// <summary>Null when <paramref name="header"/> holds the expected HMAC-SHA256 of the body after <paramref name="prefix"/>, compared in constant time.</summary>
    internal static string? VerifyHmac(byte[] key, string header, HmacEncoding encoding, string? prefix, WebhookRequest request)
    {
        var value = request.Header(header);
        if (string.IsNullOrEmpty(value))
        {
            return $"the header '{header}' is missing.";
        }

        var expected = HMACSHA256.HashData(key, request.Body.Span);
        return prefix is not null && !value.StartsWith(prefix, StringComparison.Ordinal)
            || Decode(value[(prefix?.Length ?? 0)..], encoding) is not { } given
            || !CryptographicOperations.FixedTimeEquals(expected, given)
                ? $"the signature in '{header}' does not match the body."
                : null;
    }

    private static byte[]? Decode(string text, HmacEncoding encoding)
    {
        if (encoding == HmacEncoding.Base64)
        {
            var buffer = new byte[text.Length];
            return Convert.TryFromBase64String(text, buffer, out var written) ? buffer[..written] : null;
        }

        var bytes = new byte[text.Length / 2];
        return text.Length % 2 == 0 && Convert.FromHexString(text, bytes, out _, out _) == System.Buffers.OperationStatus.Done ? bytes : null;
    }

    /// <summary>The Unix seconds of a <c>webhook-timestamp</c>, or null when it is not one.</summary>
    internal static DateTimeOffset? ParseTimestamp(string? text)
        => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
}

/// <summary>What a poll function of <c>job.RunOnPoll</c> gets: the cursor the previous poll saved, and the poll execution's services.</summary>
public sealed class PollContext
{
    internal PollContext(string? cursor, IServiceProvider services)
    {
        Cursor = cursor;
        Services = services;
    }

    /// <summary>The cursor the previous poll saved, null on the first poll; set it to where the next poll starts reading, saved once every item is enqueued.</summary>
    public string? Cursor { get; set; }

    /// <summary>The poll execution's own scope, disposed after the poll.</summary>
    public IServiceProvider Services { get; }
}

/// <summary>An item a poll found: <paramref name="Key"/> becomes the idempotency key of the job enqueued with <paramref name="Payload"/>.</summary>
/// <param name="Key">What makes the item new, such as its id and version; the job's idempotency key, never empty.</param>
/// <param name="Payload">The payload of the job enqueued for the item.</param>
public sealed record PollItem<TPayload>(string Key, TPayload Payload);

/// <summary>The poll a job runs on, as <c>job.RunOnPoll</c> declared it, run by the job <c>&lt;job&gt;:poll</c>.</summary>
/// <param name="Every">The time between two polls.</param>
/// <param name="Poll">The poll: the key and payload of each item.</param>
/// <param name="KeyTag">A reserved tag each enqueued job gets, valued with its item's key (<c>job.RunOnFiles</c>); null: none.</param>
internal sealed record PollTrigger(TimeSpan Every, Func<PollContext, CancellationToken, Task<IReadOnlyList<(string Key, object? Payload)>>> Poll, string? KeyTag = null);

/// <summary>What <c>job.RunOnFiles</c> does with a file once its job succeeds.</summary>
public enum AfterFile
{
    /// <summary>Moves the file to <see cref="FileTriggerOptions.DoneFolder"/>, under a unique name when one of the same name is there.</summary>
    Move,

    /// <summary>Deletes the file.</summary>
    Delete,
}

/// <summary>The payload of a job that runs on files (<c>job.RunOnFiles</c>): one file, claimed into <c>&lt;folder&gt;/.cronlyn/work</c>.</summary>
/// <param name="FullPath">Where the file is, under <c>&lt;folder&gt;/.cronlyn/work</c>, on every attempt and replay of the job.</param>
/// <param name="Name">The file's name in the inbox, such as <c>invoices-001.csv</c>.</param>
/// <param name="Length">The file's length in bytes when it was taken.</param>
/// <param name="LastWriteTime">The file's last write time when it was taken.</param>
public sealed record IncomingFile(string FullPath, string Name, long Length, DateTimeOffset LastWriteTime);

/// <summary>The options of <c>job.RunOnFiles</c>: how often the folder is scanned, and what happens to a file once its job succeeds.</summary>
public sealed class FileTriggerOptions
{
    internal FileTriggerOptions(string folder, string pattern)
    {
        Folder = folder;
        Pattern = pattern;
        DoneFolder = Path.Combine(folder, "done");
    }

    /// <summary>The inbox, as given to <c>job.RunOnFiles</c>.</summary>
    internal string Folder { get; }

    /// <summary>The file names to take, matched as <see cref="Directory.EnumerateFiles(string, string)"/> matches them.</summary>
    internal string Pattern { get; }

    /// <summary>The time between two scans of the folder, at least 1 second. 30 seconds by default.</summary>
    public TimeSpan Every { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>What happens to a file once its job succeeds. <see cref="AfterFile.Move"/> by default.</summary>
    public AfterFile AfterSuccess { get; set; } = AfterFile.Move;

    /// <summary>Where <see cref="AfterFile.Move"/> moves succeeded files, created when missing. <c>&lt;folder&gt;/done</c> by default.</summary>
    public string DoneFolder { get; set; }
}
