using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cronlyn.Remote;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Engine;

/// <summary>Where a job sends its result (<c>job.SendResultTo</c>): a named HttpClient, a path on its base address, and a signing secret kept in memory only.</summary>
internal sealed record ResultTarget(string Client, string Path, string? SigningSecret)
{
    /// <summary>The client and the path: never the signing secret, which a record prints by default.</summary>
    public override string ToString() => $"{Client} {Path}";
}

/// <summary>The delivery job <c>&lt;job&gt;:send</c> of each job that sends its result: registered with the job, its client checked when the node starts.</summary>
internal static class ResultDelivery
{
    /// <summary>The time the target has to answer when the sending job sets no timeout.</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The tag a delivery carries: the id of the job whose result it sends.</summary>
    internal const string SourceJobTag = "cronlyn.source-job";

    /// <summary>The longest a <c>Retry-After</c> makes a delivery wait: a longer delay, or a later date, waits this long.</summary>
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

    /// <summary>How much of the target's answer the run report keeps.</summary>
    private const int SummaryBodyLength = 200;

    /// <summary>The name of the delivery job of <paramref name="sendingJob"/>.</summary>
    internal static string JobName(string sendingJob) => $"{sendingJob}:send";

    /// <summary>
    /// Registers a delivery job for each job that sends its result, with the sending job's retry attempts and delays (not its <c>DoNotRetry</c> exceptions), queue, alert channels and timeout
    /// (30 seconds by default). Fails the configuration when a sending job returns no result, sends to a path that is not relative to the
    /// client's base address, or has a signing secret that is not a base64 key.
    /// </summary>
    internal static void Register(CronlynBuilder builder)
    {
        foreach (var job in builder.Jobs.Where(j => j.Options.ResultTarget is not null).ToList())
        {
            if (job.ResultType is null)
            {
                throw new CronlynException(
                    CronlynErrorCodes.InvalidRequest,
                    $"The job '{job.Name}' returns no result to send.",
                    "Implement IJob<TPayload, TResult> to return a result, or remove job.SendResultTo.");
            }

            var name = JobName(job.Name);
            var target = job.Options.ResultTarget!;
            if (!Uri.TryCreate(target.Path, UriKind.Relative, out _) || target.Path is ['/', ..])
            {
                // A leading '/' would drop the base address's own path; an absolute URI would bypass the client's checked base address.
                throw new CronlynException(
                    CronlynErrorCodes.InvalidRequest,
                    $"The job '{job.Name}' sends its result to the path '{target.Path}', which is not relative to the client's base address.",
                    "Give a relative path without a leading '/', such as \"api/orders\".");
            }

            if (target.SigningSecret is { } secret && !StandardWebhooks.IsValidSecret(secret))
            {
                // The message never echoes the secret.
                throw new CronlynException(
                    CronlynErrorCodes.InvalidRequest,
                    $"The signing secret of the job '{job.Name}' is not a Standard Webhooks secret.",
                    "Pass whsec_ followed by a base64 key, as your receiver's Standard Webhooks library expects.");
            }

            var options = new JobBuilder
            {
                // The delivery is idempotent, so a failure that may pass is retried whatever the job excludes: DoNotRetry protects the job's own work.
                Retry = RetryPolicy.Exponential(job.Options.Retry.Attempts, job.Options.Retry.InitialDelay, job.Options.Retry.Jitter),
                Queue = job.Options.Queue,
                AlertChannels = job.Options.AlertChannels,
                Timeout = job.Options.Timeout ?? DefaultTimeout,
            };

            // The payload is the sending job's result as JSON: a non-null payload type makes the continuation carry it.
            builder.Add(new JobDefinition(name, typeof(DeliveryJob), typeof(JsonElement), null, RemoteJson.Default.JsonElement, null, options,
                invoker: (services, context, payload, cancellationToken) => PostAsync(services, context, payload, target, cancellationToken),
                serializePayload: payload => CronlynBuilder.SerializePayload(name, payload, RemoteJson.Default.JsonElement)));
        }
    }

    /// <summary>Fails the start when the client of a sending job has no absolute base address, or one in plain HTTP outside loopback.</summary>
    internal static void CheckClients(IServiceProvider services, JobRegistry registry)
    {
        IHttpClientFactory? factory = null;
        foreach (var job in registry.All)
        {
            if (job.Options.ResultTarget is not { } target)
            {
                continue;
            }

            factory ??= services.GetRequiredService<IHttpClientFactory>();
            using var client = factory.CreateClient(target.Client);
            if (client.BaseAddress is not { IsAbsoluteUri: true } baseAddress)
            {
                throw new CronlynException(
                    CronlynErrorCodes.InvalidRequest,
                    $"The job '{job.Name}' sends its result to the HTTP client '{target.Client}', which has no absolute base address.",
                    $"Register the client with services.AddHttpClient(\"{target.Client}\", c => c.BaseAddress = new(\"https://...\")).");
            }

            if (!HttpTargets.IsHttpsOrLoopback(baseAddress))
            {
                // The base address may carry credentials: the message names the client only.
                throw new CronlynException(
                    CronlynErrorCodes.InvalidRequest,
                    $"The HTTP client '{target.Client}' must use HTTPS (http:// is accepted for localhost and loopback addresses only); the job '{job.Name}' sends its result to it.",
                    "Give the client an https:// base address.");
            }
        }
    }

    /// <summary>
    /// The delivery of a succeeded job's result, when the job sends it: payload the result, the job's tags plus
    /// <see cref="SourceJobTag"/> = its id, and its tenant. Null when the job sends nothing.
    /// </summary>
    internal static NewJob? Create(JobRegistry registry, JobExecution job, string? result, CronlynBuilder options, TimeProvider timeProvider)
    {
        if (registry.Find(job.JobName)?.Options.ResultTarget is null)
        {
            return null;
        }

        // The tags are set after CreateJob, which refuses the reserved cronlyn. prefix to users.
        var delivery = JobScheduler.CreateJob(registry.Find(JobName(job.JobName))!, result, null, options, timeProvider);
        var tags = new Dictionary<string, string>(job.Tags, StringComparer.Ordinal) { [SourceJobTag] = job.Id.ToString() };
        return delivery with { Tags = tags, Tenant = job.Tenant };
    }

    /// <summary>
    /// POSTs the result through the named client, with an <c>Idempotency-Key</c> that is the delivery's id (and, with a signing secret, the
    /// Standard Webhooks headers), and maps the answer:
    /// 2xx succeeds; 408, 429, 5xx, a network error or the timeout fail the attempt (retried, at the <c>Retry-After</c> time if any);
    /// any other status, or a followed redirect that turned the POST into another method, dead-letters the delivery with
    /// <see cref="CronlynErrorCodes.DeliveryRefused"/>. The run report says what the target answered.
    /// </summary>
    private static async Task<string?> PostAsync(IServiceProvider services, JobContext context, string? payload, ResultTarget target, CancellationToken cancellationToken)
    {
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(target.Client);

        // The engine's token, on its TimeProvider, is the only limit: the client's 100-second real-clock default would cut a longer
        // job.Timeout short. The factory returns a new HttpClient per call, so this touches this send only.
        client.Timeout = Timeout.InfiniteTimeSpan;
        var json = payload ?? "null";
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(target.Path, UriKind.Relative))
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        var id = context.JobId.ToString();
        request.Headers.Add("Idempotency-Key", id);
        if (target.SigningSecret is { } secret)
        {
            // Signed over the same UTF-8 text the content sends; the timestamp is this attempt's, so a later replay is rejected.
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            request.Headers.Add("webhook-id", id);
            request.Headers.Add("webhook-timestamp", StandardWebhooks.UnixSeconds(now));
            request.Headers.Add("webhook-signature", StandardWebhooks.Sign(secret, id, now, json));
        }

        HttpResponseMessage response;
        try
        {
            // The engine's token carries the timeout, on its TimeProvider.
            response = await client.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Its message may carry the address, and the address credentials: name the client and the error only.
            throw new HttpRequestException(exception.HttpRequestError, $"The HTTP client '{target.Client}' could not reach its target ({exception.HttpRequestError}).");
        }

        using (response)
        {
            if (response.RequestMessage is { } sent && sent.Method != HttpMethod.Post)
            {
                // A followed 301, 302 or 303 sent a GET with no body: its 2xx says nothing about the result. 307 and 308 keep the POST.
                throw new CronlynException(
                    CronlynErrorCodes.DeliveryRefused,
                    $"The HTTP client '{target.Client}' redirected the delivery to a {sent.Method}; the result was not delivered.",
                    "Point the client's base address at the target's final address, or set AllowAutoRedirect = false on its primary handler so a redirect dead-letters the delivery.");
            }

            var body = await ReadBodyAsync(response, cancellationToken);
            var status = (int)response.StatusCode;
            context.Summary = $"{status} from {target.Client}: {(body.Length > SummaryBodyLength ? body[..SummaryBodyLength] : body)}";
            if (response.IsSuccessStatusCode)
            {
                return null;
            }

            if (status is 408 or 429 or >= 500)
            {
                var retryAt = RetryAt(response.Headers.RetryAfter, services.GetRequiredService<TimeProvider>().GetUtcNow());
                throw new RetryAfterException($"The HTTP client '{target.Client}' answered HTTP {status}; the delivery is retried.", retryAt);
            }

            throw new CronlynException(
                CronlynErrorCodes.DeliveryRefused,
                $"The HTTP client '{target.Client}' refused the delivery with HTTP {status}.",
                "Read what the target answered in the run report, fix the receiver or the result, then replay the delivery.");
        }
    }

    /// <summary>When a <c>Retry-After</c> header asks for the next attempt: <paramref name="now"/> plus its delay, or its date, at most <see cref="MaxRetryAfter"/> from now; null without one.</summary>
    internal static DateTimeOffset? RetryAt(RetryConditionHeaderValue? retryAfter, DateTimeOffset now)
    {
        var at = retryAfter is null ? null : (now + retryAfter.Delta) ?? retryAfter.Date;
        return at is { } time && time > now + MaxRetryAfter ? now + MaxRetryAfter : at;
    }

    /// <summary>The job type of a delivery job: it has no class of its own.</summary>
    private sealed class DeliveryJob;

    /// <summary>The response body for the run report, or empty when it cannot be read (an unknown charset, for one): the status alone decides.</summary>
    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or IOException)
        {
            return "";
        }
    }
}

/// <summary>The rule every outgoing HTTP target of Cronlyn follows: alert webhooks and result deliveries.</summary>
internal static class HttpTargets
{
    /// <summary>True for an https:// address, or an http:// one on localhost or a loopback address.</summary>
    internal static bool IsHttpsOrLoopback(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
}

/// <summary>The request signature of <see href="https://www.standardwebhooks.com/">Standard Webhooks</see>, which a signed result delivery carries and a webhook trigger verifies.</summary>
internal static class StandardWebhooks
{
    private const string SecretPrefix = "whsec_";

    /// <summary>True when the secret is a non-empty base64 key, with or without the <c>whsec_</c> prefix.</summary>
    internal static bool IsValidSecret(string secret) => Key(secret) is not null;

    /// <summary>
    /// The <c>webhook-signature</c> header: <c>v1,</c> and the base64 HMAC-SHA256 of <c>{id}.{timestamp in Unix seconds}.{body}</c>, keyed with
    /// the base64-decoded secret. The <c>whsec_</c> prefix of the secret is optional, as in the reference libraries.
    /// </summary>
    internal static string Sign(string secret, string id, DateTimeOffset timestamp, string body)
    {
        // The message never echoes the secret.
        var key = Key(secret) ?? throw new ArgumentException("The signing secret is not a base64 key.", nameof(secret));
        var signed = Encoding.UTF8.GetBytes($"{id}.{UnixSeconds(timestamp)}.{body}");
        return $"v1,{Convert.ToBase64String(HMACSHA256.HashData(key, signed))}";
    }

    /// <summary>The <c>webhook-timestamp</c> header: the time in Unix seconds.</summary>
    internal static string UnixSeconds(DateTimeOffset timestamp) => timestamp.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    private static byte[]? Key(string secret)
    {
        var encoded = secret.StartsWith(SecretPrefix, StringComparison.Ordinal) ? secret[SecretPrefix.Length..] : secret;
        var key = new byte[encoded.Length];
        return encoded.Length > 0 && Convert.TryFromBase64String(encoded, key, out var written) ? key[..written] : null;
    }

    /// <summary>
    /// Null when one <c>v1,</c> signature of the <c>webhook-signature</c> list (the sender may rotate keys) is the signature of the request, compared
    /// in constant time, and its <c>webhook-timestamp</c> is less than 5 minutes away from <paramref name="now"/>; else why the request is refused.
    /// </summary>
    internal static string? Verify(string secret, WebhookRequest request, DateTimeOffset now)
    {
        var id = request.Header("webhook-id");
        var timestamp = request.Header("webhook-timestamp");
        var signatures = request.Header("webhook-signature");
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(signatures) || WebhookTrigger.ParseTimestamp(timestamp) is not { } sent)
        {
            return "the headers webhook-id, webhook-timestamp (Unix seconds) and webhook-signature are required.";
        }

        if ((now - sent).Duration() > WebhookTrigger.TimestampWindow)
        {
            return "its timestamp is outside the 5-minute window.";
        }

        byte[] signed = [.. Encoding.UTF8.GetBytes($"{id}.{timestamp}."), .. request.Body.Span];
        var expected = HMACSHA256.HashData(Key(secret)!, signed);
        var given = new byte[expected.Length];
        foreach (var signature in signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (signature.StartsWith("v1,", StringComparison.Ordinal)
                && Convert.TryFromBase64String(signature[3..], given, out var written)
                && CryptographicOperations.FixedTimeEquals(expected, given.AsSpan(0, written)))
            {
                return null;
            }
        }

        return "no v1 signature in 'webhook-signature' matches the body.";
    }
}
