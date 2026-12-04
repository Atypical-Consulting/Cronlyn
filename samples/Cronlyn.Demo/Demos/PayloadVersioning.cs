using Cronlyn.Storage;

namespace Cronlyn.Demo.Demos;

// Shows: payload versioning. "send-newsletter" is at payload version 2, which added Locale. Each round, a job is written the way the
// previous version of the app wrote it (version 1, no locale), straight into the storage as an older deployment would have left it.
// Before it runs, Cronlyn applies the 1 -> 2 migration, so the job receives Locale = "en". Version-2 jobs are enqueued normally.
// Visible: the logs of a send-newsletter execution ("locale en, payload written by version 1").

public sealed record NewsletterPayload(int SubscriberId, string Locale);

[CronlynJob("send-newsletter")]
public sealed class SendNewsletter(IJobScheduler jobs, ILogger<SendNewsletter> logger) : IJob<NewsletterPayload>
{
    public async Task ExecuteAsync(NewsletterPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        var stored = await jobs.GetJobAsync(context.JobId, cancellationToken);
        logger.LogInformation(
            "Sending the newsletter to subscriber {SubscriberId}, locale {Locale}, payload written by version {Version}",
            payload.SubscriberId, payload.Locale, stored?.PayloadVersion);
    }
}

public sealed class PayloadVersioningDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Payload versioning",
        "job.PayloadVersion = 2 with MigratePayload(from: 1, to: 2) adding locale = \"en\". A version-1 payload left by an older deployment runs with the migrated payload.",
        "The logs of a send-newsletter execution: 'locale en, payload written by version 1'.",
        "send-newsletter");

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddSendNewsletterJob(job =>
    {
        job.PayloadVersion = 2;
        job.MigratePayload(from: 1, to: 2, payload =>
        {
            payload["locale"] = "en";
            return payload;
        });
    });

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        await round.Jobs.EnqueueAsync<SendNewsletter>(new NewsletterPayload(300 + round.Number, "fr"), cancellationToken: cancellationToken);

        // What version 1 of the app stored: {"subscriberId": n}, no locale. Written through the storage provider, as that deployment did.
        var now = round.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        await round.Services.GetRequiredService<IJobStorage>().EnqueueAsync(
            new NewJob
            {
                Id = new JobId(Guid.CreateVersion7()),
                JobName = "send-newsletter",
                State = JobState.Enqueued,
                Payload = $$"""{"subscriberId":{{200 + round.Number}}}""",
                PayloadVersion = 1,
                CreatedAt = now,
                DueAt = now,
            },
            cancellationToken);
    }
}
