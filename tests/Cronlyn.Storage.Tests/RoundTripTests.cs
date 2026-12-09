using System.Collections.Concurrent;
using System.Data.Common;
using Cronlyn.Specs.Steps.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Storage.Tests;

/// <summary>
/// The statements the hot paths send, on every EF Core provider: each one is a round trip to the database, which costs more than anything
/// the storage computes, so their number is the cost to keep down.
/// </summary>
public abstract partial class EntityFrameworkCoreStorageTests
{
    [Fact]
    public async Task A_job_without_keys_or_tenant_is_enqueued_with_one_statement_and_no_transaction()
    {
        var (services, statements) = await RecordingAsync();
        await using (services)
        {
            await using var scope = services.CreateAsyncScope();
            var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
            await storage.PingAsync(Ct);
            statements.Clear();

            await storage.EnqueueAsync(Job(), Ct);

            statements.ShouldBe(["INSERT"]);
        }
    }

    [Fact]
    public async Task A_claim_reads_the_enqueued_and_the_due_scheduled_jobs_with_one_statement()
    {
        var (services, statements) = await RecordingAsync();
        await using (services)
        {
            await using var scope = services.CreateAsyncScope();
            var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
            var enqueued = Job(due: T0, created: T0);
            var scheduled = Job(state: JobState.Scheduled, due: T0.AddSeconds(1), created: T0.AddSeconds(-1));
            await storage.EnqueueAsync(enqueued, Ct);
            await storage.EnqueueAsync(scheduled, Ct);
            statements.Clear();

            var leases = await storage.AcquireBatchAsync(Acquire(now: T0.AddMinutes(1)), 20, Ct);

            leases.Select(l => l.Job.Id).ShouldBe([enqueued.Id, scheduled.Id]);
            // No read of the tenants: the candidates' read finds nothing once the queue has tenant rows, and here it found jobs. SQL Server
            // claims in one batch, MySQL in two commands (the transaction opened and committed in SQL).
            statements.ShouldBe(Provider switch
            {
                "SQL Server" => ["SET"],
                "MySQL" => ["SET", "UPDATE"],
                _ => ["BEGIN", "SELECT", .. ClaimStatements(2), "COMMIT"],
            });
        }
    }

    [Fact]
    public async Task A_claim_across_ten_tenants_reads_them_with_one_statement()
    {
        var (services, statements) = await RecordingAsync();
        await using (services)
        {
            await using var scope = services.CreateAsyncScope();
            var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
            for (var i = 0; i < 30; i++)
            {
                await storage.EnqueueAsync(Job(due: T0.AddSeconds(i), created: T0.AddSeconds(i)) with { Tenant = $"tenant-{i % 10}" }, Ct);
            }

            statements.Clear();

            var leases = await storage.AcquireBatchAsync(Acquire(now: T0.AddMinutes(1)), 20, Ct);

            // Two jobs of each tenant, one round after the other, each round in tenant order (no tenant served yet: by name).
            leases.Select(l => l.Job.Tenant).ShouldBe([.. Enumerable.Range(0, 20).Select(i => $"tenant-{i % 10}")]);
            leases.Select(l => l.Job.DueAt).ShouldBe([.. Enumerable.Range(0, 20).Select(i => T0.AddSeconds(i))]);

            // The read for a queue without tenants (it finds nothing), the tenants' turns, the candidates of all ten, the claim, the turns of
            // the ten served (one statement). On SQL Server the one-batch claim finds the tenant rows and stands for that first read; on
            // MySQL its read finds nothing, and its commit reads whether the queue has tenants.
            statements.ShouldBe(Provider switch
            {
                "SQL Server" => ["SET", "BEGIN", "SELECT", "SELECT", .. ClaimStatements(20), "UPDATE", "COMMIT"],
                "MySQL" => ["SET", "COMMIT;", "BEGIN", "SELECT", "SELECT", .. ClaimStatements(20), "UPDATE", "COMMIT"],
                _ => ["BEGIN", "SELECT", "SELECT", "SELECT", .. ClaimStatements(20), "UPDATE", "COMMIT"],
            });
        }
    }

    /// <summary>SQLite has no row locks: it claims each job with its own conditional UPDATE, then INSERTs the attempts. The others claim the locked rows and insert their attempts in one command.</summary>
    private string[] ClaimStatements(int jobs) => Provider == "SQLite" ? [.. Enumerable.Repeat("UPDATE", jobs), "INSERT"] : ["UPDATE"];

    private async Task<(ServiceProvider Services, ConcurrentQueue<string> Statements)> RecordingAsync()
    {
        var configure = await TestDatabases.ConfigureAsync(Provider);
        await TestDatabases.CreateTablesAsync(configure);
        var recorder = new StatementRecorder();
        var services = new ServiceCollection();
        services.AddDbContext<CronlynTestDbContext>(options =>
        {
            configure(options);
            options.AddInterceptors(recorder, recorder.Transactions);
        });
        services.AddCronlyn(c => c.UseEntityFrameworkCore<CronlynTestDbContext>());
        return (services.BuildServiceProvider(), recorder.Statements);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Records the first keyword of each statement sent, and BEGIN and COMMIT for each transaction.</summary>
    private sealed class StatementRecorder : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Statements { get; } = new();

        public TransactionRecorder Transactions => new(Statements);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            => Record(command, result);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => Record(command, result);

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
            => Record(command, result);

        private ValueTask<T> Record<T>(DbCommand command, T result)
        {
            Statements.Enqueue(command.CommandText.TrimStart().Split(' ', '\n')[0].ToUpperInvariant());
            return ValueTask.FromResult(result);
        }
    }

    private sealed class TransactionRecorder(ConcurrentQueue<string> statements) : DbTransactionInterceptor
    {
        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            statements.Enqueue("BEGIN");
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            statements.Enqueue("COMMIT");
            return Task.CompletedTask;
        }
    }
}
