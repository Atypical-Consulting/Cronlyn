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
