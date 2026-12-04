namespace Cronlyn.Demo.Demos;

// Shows: a typed job (IJob<TPayload>) enqueued with EnqueueAsync, and one DI scope per execution: each run gets a new instance of a
// scoped service. Visible: /cronlyn/jobs/send-welcome-email, and each execution's logs ("scoped service instance #n").

public sealed record WelcomeEmailPayload(int UserId);

/// <summary>A scoped service, like a DbContext: a new instance per execution.</summary>
public sealed class EmailOutbox
{
    private static int _instances;

    public int Instance { get; } = Interlocked.Increment(ref _instances);
}

[CronlynJob("send-welcome-email")]
public sealed class SendWelcomeEmail(EmailOutbox outbox, ILogger<SendWelcomeEmail> logger) : IJob<WelcomeEmailPayload>
{
    public async Task ExecuteAsync(WelcomeEmailPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Sending the welcome email to user {UserId} through scoped service instance #{Instance}", payload.UserId, outbox.Instance);
        await Task.Delay(300, cancellationToken);
    }
}

public sealed class TypedJobsDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Typed jobs and DI scopes",
        "A job with a payload, enqueued to run now. Each execution resolves its own instance of a scoped service.",
        "The job's executions; open one to see 'scoped service instance #n' in its logs.",
        "send-welcome-email");

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.Services.AddScoped<EmailOutbox>();
        cronlyn.AddSendWelcomeEmailJob();
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        await round.Jobs.EnqueueAsync<SendWelcomeEmail>(new WelcomeEmailPayload(1000 + round.Number), cancellationToken: cancellationToken);
    }
}
