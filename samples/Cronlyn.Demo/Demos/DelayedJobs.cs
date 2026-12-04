namespace Cronlyn.Demo.Demos;

// Shows: ScheduleAsync with a delay. The job is Scheduled for 30 seconds, then Enqueued and run; it never runs before its time.
// Visible: /cronlyn/jobs/send-reminder (a Scheduled row with its due time, which turns Succeeded 30 seconds later).

public sealed record ReminderPayload(string Email, string Topic);

[CronlynJob("send-reminder")]
public sealed class SendReminder(ILogger<SendReminder> logger) : IJob<ReminderPayload>
{
    public Task ExecuteAsync(ReminderPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Reminding {Email} about {Topic}", payload.Email, payload.Topic);
        return Task.CompletedTask;
    }
}

public sealed class DelayedJobsDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Delayed jobs",
        "ScheduleAsync(payload, TimeSpan.FromSeconds(30)): the job waits in Scheduled, then runs on time.",
        "A Scheduled row with its due time; it turns Succeeded 30 seconds later.",
        "send-reminder");

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddSendReminderJob();

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        await round.Jobs.ScheduleAsync<SendReminder>(
            new ReminderPayload($"user{round.Number}@example.com", "the trial ending tomorrow"), TimeSpan.FromSeconds(30), cancellationToken: cancellationToken);
    }
}
