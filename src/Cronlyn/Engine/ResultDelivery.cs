using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Cronlyn.Remote;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Engine;

/// <summary>Where a job sends its result (<c>job.SendResultTo</c>): a named HttpClient, a path on its base address, and a signing secret kept in memory only.</summary>
internal sealed record ResultTarget(string Client, string Path, string? SigningSecret);

/// <summary>The delivery job <c>&lt;job&gt;:send</c> of each job that sends its result: registered with the job, its client checked when the node starts.</summary>
internal static class ResultDelivery
{
    /// <summary>The time the target has to answer when the sending job sets no timeout.</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The tag a delivery carries: the id of the job whose result it sends.</summary>
    internal const string SourceJobTag = "cronlyn.source-job";

    /// <summary>How much of the target's answer the run report keeps.</summary>
    private const int SummaryBodyLength = 200;

    /// <summary>The name of the delivery job of <paramref name="sendingJob"/>.</summary>
    internal static string JobName(string sendingJob) => $"{sendingJob}:send";

    /// <summary>
    /// Registers a delivery job for each job that sends its result, with the sending job's retry policy, queue, alert channels and timeout
    /// (30 seconds by default). Fails the configuration when a sending job returns no result.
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
            var options = new JobBuilder
            {
                Retry = job.Options.Retry,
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
    /// POSTs the result through the named client, with an <c>Idempotency-Key</c> that is the delivery's id, and maps the answer:
    /// 2xx succeeds; 408, 429, 5xx, a network error or the timeout fail the attempt (retried, at the <c>Retry-After</c> time if any);
    /// any other status dead-letters the delivery with <see cref="CronlynErrorCodes.DeliveryRefused"/>. The run report says what the target answered.
    /// </summary>
    private static async Task<string?> PostAsync(IServiceProvider services, JobContext context, string? payload, ResultTarget target, CancellationToken cancellationToken)
    {
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(target.Client);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(target.Path, UriKind.Relative))
        {
            Content = new StringContent(payload ?? "null", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", context.JobId.ToString());
        // Task 5: the Standard Webhooks headers, from target.SigningSecret, go here.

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
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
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

    /// <summary>When a <c>Retry-After</c> header asks for the next attempt: <paramref name="now"/> plus its delay, or its date; null without one.</summary>
    internal static DateTimeOffset? RetryAt(RetryConditionHeaderValue? retryAfter, DateTimeOffset now)
        => retryAfter is null ? null : (now + retryAfter.Delta) ?? retryAfter.Date;

    /// <summary>The job type of a delivery job: it has no class of its own.</summary>
    private sealed class DeliveryJob;
}

/// <summary>The rule every outgoing HTTP target of Cronlyn follows: alert webhooks and result deliveries.</summary>
internal static class HttpTargets
{
    /// <summary>True for an https:// address, or an http:// one on localhost or a loopback address.</summary>
    internal static bool IsHttpsOrLoopback(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
}
