using System.ComponentModel.DataAnnotations;

namespace Cronlyn.Demo.Demos;

// Shows: RetryPolicy.DoNotRetry<T>(). An invalid order throws ValidationException, which retrying cannot fix: the job goes straight to
// DeadLettered after attempt 1, while valid orders succeed. Visible: /cronlyn/jobs/validate-order (one attempt on the dead-lettered rows).

public sealed record OrderPayload(int OrderId, decimal Amount);

[CronlynJob("validate-order")]
public sealed class ValidateOrder(ILogger<ValidateOrder> logger) : IJob<OrderPayload>
{
    public Task ExecuteAsync(OrderPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        if (payload.Amount <= 0)
        {
            throw new ValidationException($"Order {payload.OrderId} has a non-positive amount ({payload.Amount}).");
        }

        logger.LogInformation("Order {OrderId} is valid", payload.OrderId);
        return Task.CompletedTask;
    }
}

public sealed class DoNotRetryDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Exceptions that are not retried",
        "Retry = RetryPolicy.Exponential(5, 2s).DoNotRetry<ValidationException>(): every other round sends an order with a negative amount, which is DeadLettered after a single attempt.",
        "The dead-lettered executions of validate-order have exactly one attempt.",
        "validate-order");

    public void Register(CronlynBuilder cronlyn) => cronlyn.AddValidateOrderJob(job => job.Retry = RetryPolicy
        .Exponential(attempts: 5, initialDelay: TimeSpan.FromSeconds(2))
        .DoNotRetry<ValidationException>());

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        var amount = round.Number % 2 == 0 ? -12.50m : 49.90m;
        await round.Jobs.EnqueueAsync<ValidateOrder>(new OrderPayload(5000 + round.Number, amount), cancellationToken: cancellationToken);
    }
}
