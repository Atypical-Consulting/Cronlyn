using Cronlyn.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Storage;

/// <summary>STORAGE work package: Persistence.feature. Multi-node coordination is in <see cref="MultiNodeSteps"/>. See STEPS.md.</summary>
[Binding]
public sealed class StorageSteps(CronlynTestContext context)
{
    /// <summary>The tables <c>ApplyCronlynConfiguration</c> adds, without schema or prefix.</summary>
    private static readonly string[] CronlynTables = ["jobs", "attempts", "idempotency_keys", "nodes", "recurring_jobs", "logs", "audit", "approvals", "values", "counters", "tenants", "locks", "job_tags"];

    private const string OrderConfirmation = "send-order-confirmation";

    private DbContextOptions<CronlynTestDbContext>? _designOptions;
    private IReadOnlyList<MigrationOperation> _migration = [];
    private Exception? _buildException;
    private string _designProvider = "";
    private AsyncServiceScope? _scope;
    private IDbContextTransaction? _transaction;

    public CronlynTestContext Context { get; } = context;

    /// <summary>Stores the scenario's jobs in a new database of <paramref name="provider"/> (a container for the database servers).</summary>
    /// <param name="context">The scenario.</param>
    /// <param name="provider">A provider name of the features.</param>
    /// <param name="pooled">Registers the EF Core DbContext with <c>AddDbContextPool</c> instead of <c>AddDbContext</c>.</param>
    /// <param name="inOpsSchema">Uses <see cref="CronlynOpsTestDbContext"/>, whose model calls <c>ApplyCronlynConfiguration("ops")</c>.</param>
    public static async Task UseProviderAsync(CronlynTestContext context, string provider, bool pooled = false, bool inOpsSchema = false)
    {
        switch (provider)
        {
            case "Redis":
                var configuration = await TestDatabases.RedisAsync();
                context.Storage = c => c.UseRedis(configuration);
                return;
            case "Redis Cluster":
                var cluster = await TestDatabases.RedisClusterAsync();
                context.Storage = c => c.UseRedis(cluster);
                return;
            case "Redis with TLS":
                var tls = await TestDatabases.RedisTlsAsync();
                context.Storage = c => c.UseRedis(tls);
                return;
        }

        var configure = await TestDatabases.ConfigureAsync(provider);
        await TestDatabases.CreateTablesAsync(configure, inOpsSchema);
        if (inOpsSchema)
        {
            context.Storage = c => c.UseEntityFrameworkCore<CronlynOpsTestDbContext>();
            context.ServiceConfiguration.Add(services => services.AddDbContext<CronlynOpsTestDbContext>(configure));
            return;
        }

        context.Storage = c => c.UseEntityFrameworkCore<CronlynTestDbContext>();
        context.ServiceConfiguration.Add(services => _ = pooled
            ? services.AddDbContextPool<CronlynTestDbContext>(configure)
            : services.AddDbContext<CronlynTestDbContext>(configure));
    }

    [AfterScenario(Order = 100)]
    public async Task DisposeTransactionAsync()
    {
        if (_transaction is not null)
        {
            await _transaction.DisposeAsync();
        }

        if (_scope is { } scope)
        {
            await scope.DisposeAsync();
        }
    }

    // ---------------------------------------------------------------- restart

    [Given(@"^Cronlyn is configured with the ""([^""]+)"" provider$")]
    public async Task GivenCronlynIsConfiguredWithTheProvider(string provider)
    {
        await UseProviderAsync(Context, provider);
        Context.EnsureJobRegistered(CronlynTestContext.DefaultJobName);
    }

    /// <summary>The job is due a minute later, so that it is still pending when the nodes stop (the clock does not move until the Then step).</summary>
    [When(@"^a job is scheduled for later and the application restarts$")]
    public async Task WhenAJobIsScheduledForLaterAndTheApplicationRestarts()
    {
        await Context.EnsureStartedAsync();
        Context.LastJobId = await Context.Scheduler.ScheduleAsync(CronlynTestContext.DefaultJobName, null, Context.Clock.GetUtcNow().AddMinutes(1));
        await Context.RestartAsync();
    }

    [Then(@"^the job is still pending and runs after restart$")]
    public async Task ThenTheJobIsStillPendingAndRunsAfterRestart()
    {
        var id = Context.LastJobId!.Value;
        ((await Context.JobStorage.GetJobAsync(id))?.State).ShouldBe(JobState.Scheduled);

        await Context.AdvanceAsync(TimeSpan.FromMinutes(1));

        Context.Runs.Of(CronlynTestContext.DefaultJobName).Where(r => r.JobId == id).ShouldHaveSingleItem();
        ((await Context.JobStorage.GetJobAsync(id))?.State).ShouldBe(JobState.Succeeded);
    }

    // ---------------------------------------------------------------- migrations

    [Given(@"^an application DbContext on (PostgreSQL|SQL Server|SQLite|MySQL)$")]
    public void GivenAnApplicationDbContextOn(string provider)
    {
        // Design time only: no server is contacted.
        var options = new DbContextOptionsBuilder<CronlynTestDbContext>();
        _ = provider switch
        {
            "PostgreSQL" => options.UseNpgsql("Host=localhost;Database=app"),
            "SQL Server" => options.UseSqlServer("Server=localhost;Database=app"),
            "SQLite" => options.UseSqlite("Data Source=app.db"),
            _ => options.UseMySQL("Server=localhost;Database=app"),
        };
        _designOptions = options.Options;
        _designProvider = provider;
    }

    /// <summary>The test DbContext calls it in <c>OnModelCreating</c>; this computes what the next migration contains, as <c>dotnet ef migrations add</c> does.</summary>
    [When(@"^I call modelBuilder\.ApplyCronlynConfiguration\(\)$")]
    public void WhenICallApplyCronlynConfiguration()
    {
        using var db = new CronlynTestDbContext(_designOptions!);
        var model = db.GetService<IDesignTimeModel>().Model;
        _migration = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel());
    }

    [When(@"^I call modelBuilder\.ApplyCronlynConfiguration\(""([^""]*)""\)$")]
    public void WhenICallApplyCronlynConfigurationWithASchema(string schema)
    {
        try
        {
            var options = new DbContextOptionsBuilder<CronlynSchemaTestDbContext>();
            _ = _designProvider switch
            {
                "PostgreSQL" => options.UseNpgsql("Host=localhost;Database=app"),
                "SQL Server" => options.UseSqlServer("Server=localhost;Database=app"),
                "SQLite" => options.UseSqlite("Data Source=app.db"),
                _ => options.UseMySQL("Server=localhost;Database=app"),
            };
            using var db = new CronlynSchemaTestDbContext(options.Options, schema);
            var model = db.GetService<IDesignTimeModel>().Model;
            _migration = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel());
        }
        catch (Exception e)
        {
            _buildException = e;
        }
    }

    [Then(@"^building the model throws an ArgumentException naming ""([^""]+)""$")]
    public void ThenBuildingTheModelThrowsAnArgumentException(string parameter)
    {
        // EF Core may wrap what OnModelCreating throws; accept either shape.
        var argument = (_buildException is ArgumentException a ? a : _buildException?.InnerException as ArgumentException).ShouldNotBeNull();
        argument.ParamName.ShouldBe(parameter);
    }

    [Then(@"^it creates no table in schema ""([^""]+)""$")]
    public void ThenItCreatesNoTableInSchema(string schema)
    {
        _migration.OfType<CreateTableOperation>().ShouldNotBeEmpty();
        _migration.OfType<CreateTableOperation>().Where(t => t.Schema == schema).ShouldBeEmpty();
    }

    [Then(@"^the next EF Core migration creates the Cronlyn tables in schema ""([^""]+)""$")]
    public void ThenTheNextMigrationCreatesTheTablesInSchema(string schema)
    {
        _migration.OfType<EnsureSchemaOperation>().ShouldContain(o => o.Name == schema);
        var tables = _migration.OfType<CreateTableOperation>().Where(t => t.Schema == schema).Select(t => t.Name);
        tables.Order().ShouldBe(CronlynTables.Order());
    }

    [Then(@"^the next EF Core migration creates the Cronlyn tables with the prefix ""([^""]+)""$")]
    public void ThenTheNextMigrationCreatesTheTablesWithThePrefix(string prefix)
    {
        _migration.OfType<EnsureSchemaOperation>().ShouldBeEmpty();
        var tables = _migration.OfType<CreateTableOperation>().Where(t => t.Name.StartsWith(prefix, StringComparison.Ordinal));
        foreach (var t in tables)
        {
            t.Schema.ShouldBeNull();
        }
        tables.Select(t => t.Name).Order().ShouldBe(CronlynTables.Select(t => prefix + t).Order());
    }

    // ---------------------------------------------------------------- transaction

    [Given(@"^an open EF Core transaction that inserts an order$")]
    public async Task GivenAnOpenTransactionThatInsertsAnOrder()
    {
        await UseProviderAsync(Context, "SQLite");
        Context.ClientMode = true; // enqueueing is the subject: no engine needed
        Context.EnsureJobRegistered(OrderConfirmation);
        var node = await Context.EnsureStartedAsync();

        var scope = node.Host.Services.CreateAsyncScope();
        _scope = scope;
        var db = scope.ServiceProvider.GetRequiredService<CronlynTestDbContext>();
        _transaction = await db.Database.BeginTransactionAsync();
        db.Orders.Add(new TestOrder { Customer = "ACME" });
        await db.SaveChangesAsync();
    }

    [When(@"^I enqueue ""([^""]+)"" in that transaction$")]
    public async Task WhenIEnqueueInThatTransaction(string jobName)
        => Context.LastJobId = await _scope!.Value.ServiceProvider.GetRequiredService<IJobScheduler>().EnqueueAsync(jobName);

    [When(@"^the transaction is rolled back$")]
    public Task WhenTheTransactionIsRolledBack() => _transaction!.RollbackAsync();

    [Then(@"^no job exists$")]
    public async Task ThenNoJobExists()
    {
        await using var scope = Context.FirstNode.Host.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();
        (await storage.GetJobAsync(Context.LastJobId!.Value)).ShouldBeNull();
        (await storage.CountJobsAsync(new JobQuery())).ShouldBe(0);
        (await scope.ServiceProvider.GetRequiredService<CronlynTestDbContext>().Orders.ToListAsync()).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- DbContext registration

    private readonly List<JobId> _enqueued = [];

    [Given(@"^Cronlyn stores jobs in ""([^""]+)"" through the application's DbContext, registered with (AddDbContext|AddDbContextPool)$")]
    public async Task GivenCronlynStoresJobsThroughTheApplicationsDbContext(string provider, string registration)
    {
        await UseProviderAsync(Context, provider, pooled: registration == "AddDbContextPool");
        Context.EnsureJobRegistered(OrderConfirmation);
        Context.EnsureJobRegistered(CronlynTestContext.DefaultJobName);
    }

    /// <summary>Each transaction in its own scope, as two requests: with pooling, the second gets the DbContext the first gave back.</summary>
    [When(@"^an order and ""([^""]+)"" are saved in a transaction that is rolled back, then in one that commits$")]
    public async Task WhenAnOrderAndAJobAreSavedInTwoTransactions(string jobName)
    {
        await Context.EnsureStartedAsync();
        foreach (var (customer, commit) in new[] { ("rolled-back", false), ("committed", true) })
        {
            await using var scope = Context.FirstNode.Host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CronlynTestDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Orders.Add(new TestOrder { Customer = customer });
            await db.SaveChangesAsync();
            var id = await scope.ServiceProvider.GetRequiredService<IJobScheduler>().EnqueueAsync(jobName);
            if (commit)
            {
                await transaction.CommitAsync();
                Context.LastJobId = id;
            }
            else
            {
                await transaction.RollbackAsync();
            }
        }
    }

    /// <summary>Every node enqueues its share; all of them run before the step ends.</summary>
    [When(@"^(\d+) more jobs are enqueued(?: across the nodes)?$")]
    public async Task WhenMoreJobsAreEnqueuedAcrossTheNodes(int count)
    {
        for (var i = 0; i < count; i++)
        {
            _enqueued.Add(await Context.Nodes[i % Context.Nodes.Count].Scheduler.EnqueueAsync(CronlynTestContext.DefaultJobName));
        }

        await Context.WaitUntilIdleAsync();
    }

    [Then(@"^only the committed order is stored$")]
    public async Task ThenOnlyTheCommittedOrderIsStored()
    {
        await using var scope = Context.FirstNode.Host.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<CronlynTestDbContext>().Orders.Select(o => o.Customer).ToListAsync()).ShouldBe(["committed"]);
    }

    [Then(@"^the committed ""([^""]+)"" and the (\d+) jobs each run exactly once$")]
    public async Task ThenTheCommittedJobAndTheJobsEachRunExactlyOnce(string jobName, int count)
    {
        Context.Runs.Of(jobName).Select(r => r.JobId).ShouldBe([Context.LastJobId!.Value]);
        _enqueued.Count.ShouldBe(count);
        Context.Runs.Of(CronlynTestContext.DefaultJobName).Select(r => r.JobId.Value).Order().ShouldBe(_enqueued.Select(id => id.Value).Order());
        (await Context.JobStorage.CountJobsAsync(new JobQuery { States = [JobState.Succeeded] })).ShouldBe(count + 1);
        (await Context.JobStorage.CountJobsAsync(new JobQuery())).ShouldBe(count + 1); // the rolled-back job was never stored
    }

    // ---------------------------------------------------------------- schema

    private const string Limited = "limited-sync";
    private const string Recurring = "hourly-sync";
    private readonly List<JobId> _bulk = [];

    [Given(@"^Cronlyn stores jobs in ""([^""]+)"" through the application's DbContext, whose model calls ApplyCronlynConfiguration\(""ops""\)$")]
    public async Task GivenCronlynStoresJobsInTheOpsSchema(string provider)
    {
        await UseProviderAsync(Context, provider, inOpsSchema: true);
        Context.EnsureJobRegistered(CronlynTestContext.DefaultJobName);
        Context.RegisterJob(Limited, job => job.MaxConcurrency = 1);
        Context.RegisterJob(Recurring, job => job.RunOn("0 * * * *"));
    }

    [When(@"^(\d+) jobs are enqueued, one job with a concurrency limit of (\d+) is enqueued (\d+) times, and a recurring job of ""([^""]+)"" comes due$")]
    public async Task WhenJobsAreEnqueuedAndARecurringJobComesDue(int count, int limit, int times, string recurring)
    {
        _ = (limit, recurring); // registered by the Given
        await Context.EnsureStartedAsync();
        for (var i = 0; i < count; i++)
        {
            _bulk.Add(await Context.Scheduler.EnqueueAsync(CronlynTestContext.DefaultJobName));
        }

        for (var i = 0; i < times; i++)
        {
            _bulk.Add(await Context.Scheduler.EnqueueAsync(Limited));
        }

        await Context.AdvanceAsync(TimeSpan.FromHours(1));
        await Context.WaitUntilIdleAsync();
    }

    [Then(@"^every job runs exactly once$")]
    public void ThenEveryJobRunsExactlyOnce()
    {
        var runs = Context.Runs.All.Where(r => r.JobName != Recurring).Select(r => r.JobId.Value).Order();
        runs.ShouldBe(_bulk.Select(id => id.Value).Order());
        Context.Runs.Of(Recurring).Count.ShouldBe(1);
    }

    [Then(@"^the ""locks"" table in ""([^""]+)"" holds the concurrency row$")]
    public async Task ThenTheLocksTableHoldsTheConcurrencyRow(string location)
    {
        await using var scope = Context.FirstNode.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CronlynOpsTestDbContext>();
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // the location is a table name written in the feature file, not user input
        command.CommandText = $"SELECT COUNT(*) FROM {location}";
#pragma warning restore CA2100
        Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture).ShouldBe(1);
    }

    // ---------------------------------------------------------------- retention

    private readonly Dictionary<JobState, JobId> _old = [];
    private JobId _recent;

    /// <summary>Also seeds executions finished 40 days ago in every final state, and one succeeded yesterday.</summary>
    [Given(@"^a retention of (\d+) days for finished executions$")]
    public async Task GivenARetentionOfDaysForFinishedExecutions(int days)
    {
        Context.CronlynConfiguration.Add(c => c.Retention = TimeSpan.FromDays(days));
        var storage = Context.SharedInMemoryStorage; // the default storage of the scenario, filled before the nodes start
        var now = Context.Clock.GetUtcNow();
        foreach (var state in new[] { JobState.Succeeded, JobState.Skipped, JobState.Expired, JobState.Cancelled, JobState.DeadLettered })
        {
            _old[state] = await SeedFinishedAsync(storage, state, now.AddDays(-days - 10));
        }

        _recent = await SeedFinishedAsync(storage, JobState.Succeeded, now.AddDays(-1));
    }

    private static async Task<JobId> SeedFinishedAsync(IJobStorage storage, JobState state, DateTimeOffset at)
    {
        const string name = "retention-sample";
        var job = new NewJob
        {
            Id = new JobId(Guid.CreateVersion7(at)), JobName = name, State = JobState.Enqueued, CreatedAt = at, DueAt = at,
            ExpiresAt = state == JobState.Expired ? at : null,
        };
        await storage.EnqueueAsync(job);
        switch (state)
        {
            case JobState.Expired:
                await storage.ExpireJobsAsync(at);
                break;
            case JobState.Cancelled:
                await storage.RequestCancellationAsync(job.Id, at);
                break;
            default:
                var lease = await storage.TryAcquireAsync(new AcquireRequest { NodeId = "seed", Queues = ["default"], JobNames = [name], Now = at })
                            ?? throw new InvalidOperationException("The seeded job was not acquired.");
                var outcome = state switch { JobState.Succeeded => AttemptOutcome.Succeeded, JobState.Skipped => AttemptOutcome.Skipped, _ => AttemptOutcome.Failed };
                await storage.CompleteAttemptAsync(lease, new AttemptCompletion { Outcome = outcome, NewState = state, FinishedAt = at });
                break;
        }

        return job.Id;
    }

    /// <summary>The engine runs the cleanup once a day: a day of (fake) time passes.</summary>
    [When(@"^the daily cleanup runs$")]
    public Task WhenTheDailyCleanupRuns() => Context.AdvanceAsync(TimeSpan.FromDays(1));

    [Then(@"^succeeded, skipped, expired and cancelled executions that finished more than (\d+) days ago are deleted$")]
    public async Task ThenOldFinishedExecutionsAreDeleted(int days)
    {
        _ = days; // seeded by the Given, 10 days past its retention
        foreach (var state in new[] { JobState.Succeeded, JobState.Skipped, JobState.Expired, JobState.Cancelled })
        {
            (await Context.JobStorage.GetJobAsync(_old[state])).ShouldBeNull($"The {state} execution was not deleted.");
        }

        (await Context.JobStorage.GetJobAsync(_recent)).ShouldNotBeNull();
    }

    [Then(@"^dead-lettered executions are kept$")]
    public async Task ThenDeadLetteredExecutionsAreKept()
        => ((await Context.JobStorage.GetJobAsync(_old[JobState.DeadLettered]))?.State).ShouldBe(JobState.DeadLettered);
}
