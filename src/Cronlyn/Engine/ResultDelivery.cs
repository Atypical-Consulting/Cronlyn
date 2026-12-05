using System.Text.Json;
using Cronlyn.Remote;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Engine;

/// <summary>Where a job sends its result (<c>job.SendResultTo</c>): a named HttpClient, a path on its base address, and a signing secret kept in memory only.</summary>
internal sealed record ResultTarget(string Client, string Path, string? SigningSecret);

/// <summary>The delivery job <c>&lt;job&gt;:send</c> of each job that sends its result: registered with the job, its client checked when the node starts.</summary>
internal static class ResultDelivery
{
    /// <summary>The time the target has to answer when the sending job sets no timeout.</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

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
            var options = new JobBuilder
            {
                Retry = job.Options.Retry,
                Queue = job.Options.Queue,
                AlertChannels = job.Options.AlertChannels,
                Timeout = job.Options.Timeout ?? DefaultTimeout,
            };

            // The payload is the sending job's result as JSON: a non-null payload type makes the continuation carry it.
            builder.Add(new JobDefinition(name, typeof(DeliveryJob), typeof(JsonElement), null, RemoteJson.Default.JsonElement, null, options,
                invoker: (_, _, _, _) => Task.FromResult<string?>(null), // nothing enqueues a delivery yet: the POST comes with the continuation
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
