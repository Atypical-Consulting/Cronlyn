namespace Cronlyn.AotSample;

public sealed record WelcomeEmailPayload(int UserId, string Email, IReadOnlyList<string> Tags);

[CronlynJob("send-welcome-email")]
public sealed class SendWelcomeEmail : IJob<WelcomeEmailPayload>
{
    public Task ExecuteAsync(WelcomeEmailPayload payload, JobContext context, CancellationToken cancellationToken)
        => payload is { UserId: 42, Email: "ada@example.com", Tags: ["welcome"] }
            ? Task.CompletedTask
            : throw new InvalidOperationException($"The payload did not round-trip: {payload}");
}
