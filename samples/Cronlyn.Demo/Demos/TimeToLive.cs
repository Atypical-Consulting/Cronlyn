namespace Cronlyn.Demo.Demos;

// Shows: time-to-live. One-time passwords are useless when late: each is enqueued with TimeToLive = 3 s. "send-otp" runs one at a time
// (MaxConcurrency = 1) and takes 2 s, so in a burst of 4 the first two are sent and the last two wait past their TTL and end Expired,
// without running. Visible: /cronlyn/jobs/send-otp (Succeeded and Expired rows, the Expired ones with no attempt).

public sealed record OtpPayload(string Phone);

[CronlynJob("send-otp")]
public sealed class SendOtp(ILogger<SendOtp> logger) : IJob<OtpPayload>
{
    public async Task ExecuteAsync(OtpPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Sending a one-time password to {Phone}", payload.Phone);
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
    }
}

public sealed class TimeToLiveDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Time-to-live",
        "4 send-otp jobs with TimeToLive = 3 s, run one at a time (2 s each): the last ones are still waiting when their TTL runs out and end Expired.",
        "send-otp rows in Expired, with no attempt.",
        "send-otp");

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddSendOtpJob(job => job.MaxConcurrency = 1);

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        for (var i = 1; i <= 4; i++)
        {
            await round.Jobs.EnqueueAsync<SendOtp>(
                new OtpPayload($"+32 470 00 {round.Number % 100:00} {i:00}"), new EnqueueOptions { TimeToLive = TimeSpan.FromSeconds(3) }, cancellationToken);
        }
    }
}
