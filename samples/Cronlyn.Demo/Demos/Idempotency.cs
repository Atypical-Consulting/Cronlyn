namespace Cronlyn.Demo.Demos;

// Shows: idempotency keys. Each round enqueues "charge-order" twice with the same key (a double-clicked "Pay" button, a webhook
// delivered twice): the second call creates nothing and returns the id of the first job.
// Visible: the line below (both returned ids), and one execution per order in /cronlyn/jobs/charge-order.

public sealed record ChargePayload(int OrderId, decimal Amount);

[CronlynJob("charge-order")]
public sealed class ChargeOrder(ILogger<ChargeOrder> logger) : IJob<ChargePayload>
{
    public async Task ExecuteAsync(ChargePayload payload, JobContext context, CancellationToken cancellationToken)
    {
        // Idempotency keys prevent duplicate enqueues, not duplicate runs: the charge itself uses the job id as its own deduplication key.
        logger.LogInformation("Charging order {OrderId}: {Amount} EUR, payment reference {Reference}", payload.OrderId, payload.Amount, context.JobId);
        await Task.Delay(400, cancellationToken);
    }
}

public sealed class IdempotencyDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Idempotency keys",
        "EnqueueAsync twice with IdempotencyKey = \"order-<n>\": the second call returns the first job's id and creates nothing.",
        "The grey box: both calls returned the same id. charge-order has one execution per order.",
        "charge-order");

    public IReadOnlyList<string> Facts { get; private set; } = [];

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddChargeOrderJob(job => job.Queue = "critical");

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        var key = $"order-{Guid.NewGuid().ToString("N")[..6]}";
        var payload = new ChargePayload(9000 + round.Number, 42.50m);
        var first = await round.Jobs.EnqueueAsync<ChargeOrder>(payload, new EnqueueOptions { IdempotencyKey = key }, cancellationToken);
        var second = await round.Jobs.EnqueueAsync<ChargeOrder>(payload, new EnqueueOptions { IdempotencyKey = key }, cancellationToken);
        Facts = [$"Key {key}: first call returned {first}, second call returned {second} ({(first == second ? "the same job" : "a different job")})."];
    }
}
