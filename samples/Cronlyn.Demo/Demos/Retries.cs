namespace Cronlyn.Demo.Demos;

// Shows: retry policies, the dead letter state and replay.
// - "sync-invoices" fails twice with HttpRequestException, then succeeds: attempts 1 and 2 Failed, 3 Succeeded, delays 1s then 2s (±20%).
// - "import-bank-statement" fails 3 times and is DeadLettered; on the next round the demo replays it with RetryAsync (as an operator
//   would from the dashboard), and the replay, attempt 4, succeeds.
// Visible: each execution's Attempts table (outcome, exception, timing). Replay any dead-lettered job yourself with its Retry button.

public sealed record InvoiceBatch(int Number);

[CronlynJob("sync-invoices")]
public sealed class SyncInvoices(ILogger<SyncInvoices> logger) : IJob<InvoiceBatch>
{
    public Task ExecuteAsync(InvoiceBatch payload, JobContext context, CancellationToken cancellationToken)
    {
        if (context.Attempt < 3)
        {
            logger.LogWarning("Invoice API answered 502 on attempt {Attempt}", context.Attempt);
            throw new HttpRequestException("Bad gateway from the invoice API.");
        }

        logger.LogInformation("Synced invoice batch {Number}", payload.Number);
        return Task.CompletedTask;
    }
}

public sealed record BankStatement(string Account);

[CronlynJob("import-bank-statement")]
public sealed class ImportBankStatement(ILogger<ImportBankStatement> logger) : IJob<BankStatement>
{
    public Task ExecuteAsync(BankStatement payload, JobContext context, CancellationToken cancellationToken)
    {
        // The bank's feed is down for the first 3 attempts; the replay (attempt 4) finds it back.
        if (context.Attempt <= 3)
        {
            throw new IOException($"The bank feed for {payload.Account} is unavailable.");
        }

        logger.LogInformation("Imported the statement of {Account} on attempt {Attempt}", payload.Account, context.Attempt);
        return Task.CompletedTask;
    }
}

public sealed class RetriesDemo : IDemo
{
    private JobId? _deadLettered;

    public DemoInfo Info { get; } = new(
        "Retries, dead letter and replay",
        "sync-invoices succeeds on its 3rd attempt (exponential back-off from 1 second). import-bank-statement uses its 3 attempts, is DeadLettered, and is replayed on the next round: the replay is attempt 4 and succeeds.",
        "Open an execution: the Attempts table lists each outcome and exception. The replay is in the audit log.",
        "sync-invoices", "import-bank-statement");

    public IReadOnlyList<string> Facts { get; private set; } = [];

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.AddSyncInvoicesJob(job => job.Retry = RetryPolicy.Exponential(attempts: 4, initialDelay: TimeSpan.FromSeconds(1), jitter: 0.2));
        cronlyn.AddImportBankStatementJob(job => job.Retry = RetryPolicy.Exponential(attempts: 3, initialDelay: TimeSpan.FromSeconds(1)));
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        var jobs = round.Jobs;
        await jobs.EnqueueAsync<SyncInvoices>(new InvoiceBatch(round.Number), cancellationToken: cancellationToken);

        if (_deadLettered is { } id && await jobs.GetJobAsync(id, cancellationToken) is { State: JobState.DeadLettered })
        {
            await jobs.RetryAsync(id, cancellationToken);
            Facts = [$"Replayed dead-lettered job {id} with IJobScheduler.RetryAsync."];
        }

        _deadLettered = await jobs.EnqueueAsync<ImportBankStatement>(new BankStatement($"BE71 0961 2345 {6700 + round.Number}"), cancellationToken: cancellationToken);
    }
}
