namespace Cronlyn.Demo.Demos;

// Shows: chaining with continuation and compensation.
// - import-catalog -> rebuild-search-index: when the import succeeds, the index job is enqueued with the import's output as its payload.
// - reserve-stock -> charge-card, compensated by release-stock: every other order's card is declined, charge-card is DeadLettered,
//   and release-stock is enqueued to give the reserved stock back.
// Visible: /cronlyn/jobs/rebuild-search-index (its payload is the import's result), /cronlyn/jobs/release-stock (one per declined card).

public sealed record ImportCatalogPayload(string Region);

public sealed record CatalogImported(string Region, int Products);

[CronlynJob("import-catalog")]
public sealed class ImportCatalog : IJob<ImportCatalogPayload, CatalogImported>
{
    public async Task<CatalogImported> ExecuteAsync(ImportCatalogPayload payload, JobContext context, CancellationToken cancellationToken)
    {
        await Task.Delay(800, cancellationToken);
        return new CatalogImported(payload.Region, 1250);
    }
}

[CronlynJob("rebuild-search-index")]
public sealed class RebuildSearchIndex(ILogger<RebuildSearchIndex> logger) : IJob<CatalogImported>
{
    public Task ExecuteAsync(CatalogImported payload, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Indexing {Products} products of region {Region}", payload.Products, payload.Region);
        return Task.CompletedTask;
    }
}

public sealed record StockOrder(int OrderId, bool CardDeclined);

public sealed record StockReservation(int OrderId, string ReservationId, bool CardDeclined);

[CronlynJob("reserve-stock")]
public sealed class ReserveStock : IJob<StockOrder, StockReservation>
{
    public Task<StockReservation> ExecuteAsync(StockOrder payload, JobContext context, CancellationToken cancellationToken)
        => Task.FromResult(new StockReservation(payload.OrderId, $"rsv-{payload.OrderId}", payload.CardDeclined));
}

[CronlynJob("charge-card")]
public sealed class ChargeCard(ILogger<ChargeCard> logger) : IJob<StockReservation, StockReservation>
{
    public Task<StockReservation> ExecuteAsync(StockReservation payload, JobContext context, CancellationToken cancellationToken)
    {
        if (payload.CardDeclined)
        {
            throw new InvalidOperationException($"The card for order {payload.OrderId} was declined (insufficient funds).");
        }

        logger.LogInformation("Charged order {OrderId}", payload.OrderId);
        return Task.FromResult(payload);
    }
}

[CronlynJob("release-stock")]
public sealed class ReleaseStock(ILogger<ReleaseStock> logger) : IJob<StockReservation>
{
    public Task ExecuteAsync(StockReservation payload, JobContext context, CancellationToken cancellationToken)
    {
        logger.LogInformation("Released reservation {ReservationId} of order {OrderId}", payload.ReservationId, payload.OrderId);
        return Task.CompletedTask;
    }
}

public sealed class ChainingDemo : IDemo
{
    public DemoInfo Info { get; } = new(
        "Chaining and compensation",
        "Chain().Then<ImportCatalog>(...).Then<RebuildSearchIndex>(): the second job receives the first one's output. Chain().Then<ReserveStock>(...).Then<ChargeCard>().CompensateWith<ReleaseStock>(): a declined card triggers release-stock.",
        "rebuild-search-index runs after each import; release-stock runs after each dead-lettered charge-card.",
        "import-catalog", "rebuild-search-index", "reserve-stock", "charge-card", "release-stock");

    public void Register(CronlynBuilder cronlyn)
    {
        cronlyn.AddImportCatalogJob();
        cronlyn.AddRebuildSearchIndexJob();
        cronlyn.AddReserveStockJob();
        cronlyn.AddChargeCardJob(job => job.Retry = RetryPolicy.Exponential(attempts: 2, initialDelay: TimeSpan.FromSeconds(1)));
        cronlyn.AddReleaseStockJob();
    }

    public async Task RunAsync(DemoRound round, CancellationToken cancellationToken)
    {
        string[] regions = ["eu", "us", "apac"];
        await round.Jobs.Chain()
            .Then<ImportCatalog>(new ImportCatalogPayload(regions[round.Number % regions.Length]))
            .Then<RebuildSearchIndex>()
            .EnqueueAsync(cancellationToken);

        await round.Jobs.Chain()
            .Then<ReserveStock>(new StockOrder(7000 + round.Number, CardDeclined: round.Number % 2 == 0))
            .Then<ChargeCard>()
            .CompensateWith<ReleaseStock>()
            .EnqueueAsync(cancellationToken);
    }
}
