namespace Cronlyn.Demo.Demos;

// Shows: failure diagnosis and secret redaction. "charge-legacy-gateway" always times out, after logging a connection string with a
// password. After 3 attempts it is DeadLettered. Its execution page has an Explain button: IFailureExplainer builds the facts (error
// groups, attempts, log lines with the password replaced by [REDACTED]) and the default model writes the summary, probable cause and
// fixes (the scripted model works from those facts only). The MCP tool explain_failure returns the same thing.
// Visible: open a dead-lettered charge-legacy-gateway execution and press Explain; replay it with Retry. The home page's
// "Enqueue a failing job" button starts one on demand.

public sealed record GatewayCharge(int OrderId);

[CronlynJob("charge-legacy-gateway")]
public sealed class ChargeLegacyGateway(ILogger<ChargeLegacyGateway> logger) : IJob<GatewayCharge>
{
    public Task ExecuteAsync(GatewayCharge payload, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogWarning("Connecting with Server=gateway.internal;User Id=billing;Password=hunter2 for order {OrderId}", payload.OrderId);
        throw new TimeoutException("The legacy payment gateway did not answer within 30 seconds.");
    }
}

public sealed class FailureDiagnosisDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Failure diagnosis and secret redaction",
        "charge-legacy-gateway always times out and is DeadLettered after 3 attempts. Press Explain on its execution page: a summary, probable cause and fixes from the attempts and the redacted logs.",
        "A dead-lettered execution's page: Explain. The logged password shows as [REDACTED] in what is sent to the model and to MCP clients.",
        "charge-legacy-gateway");

    public void Register(CronlynBuilder cronlyn)
        => cronlyn.AddChargeLegacyGatewayJob(job => job.Retry = RetryPolicy.Exponential(attempts: 3, initialDelay: TimeSpan.FromSeconds(1)));

    // The home page's "Enqueue a failing job" button: enqueues one now and opens its execution page, which updates live.
    public void Map(WebApplication app)
        => app.MapPost("/demo/try/failure", async (IJobScheduler jobs, CancellationToken cancellationToken) =>
        {
            var id = await jobs.EnqueueAsync<ChargeLegacyGateway>(new GatewayCharge(Random.Shared.Next(9000, 9999)), cancellationToken: cancellationToken);
            return Results.LocalRedirect($"/cronlyn/executions/{id}");
        });

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        // Every third round, so dead-lettered jobs do not pile up.
        if (round.Number % 3 == 0)
        {
            await round.Jobs.EnqueueAsync<ChargeLegacyGateway>(new GatewayCharge(8800 + round.Number), cancellationToken: cancellationToken);
        }
    }
}
