using Cronlyn.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Microsoft.EntityFrameworkCore;

/// <summary>Adds Cronlyn's tables to an EF Core model (<c>ApplyCronlynConfiguration</c>).</summary>
public static class CronlynModelBuilderExtensions
{
    internal const string Schema = "cronlyn";
    internal const string Prefix = "cronlyn_";

    /// <summary>
    /// Adds the Cronlyn tables to the model: in the <c>cronlyn</c> schema, or with the <c>cronlyn_</c> prefix on providers without schemas
    /// (SQLite, MySQL). Your next migration creates them.
    /// </summary>
    public static ModelBuilder ApplyCronlynConfiguration(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        // ponytail: the provider is recognized by the annotations its conventions put on the model before OnModelCreating
        // (SQL Server and Npgsql support schemas; SQLite and MySQL do not, and MySQL would read a schema as another database).
        var annotations = modelBuilder.Model.GetAnnotations().ToList();
        var sqlServer = annotations.Any(a => a.Name.StartsWith("SqlServer:", StringComparison.Ordinal));
        var schemas = sqlServer || annotations.Any(a => a.Name.StartsWith("Npgsql:", StringComparison.Ordinal));
        var schema = schemas ? Schema : null;
        var prefix = schemas ? "" : Prefix;

        // Tags compare exactly. SQL Server and MySQL compare text case-insensitively by default, so the tag columns get a binary collation
        // (PostgreSQL and SQLite already compare ordinally). MySQL leaves no annotation of its own: it is the provider with 64-character names.
        var mySql = !schemas && (annotations.Any(a => a.Name.StartsWith("MySql:", StringComparison.OrdinalIgnoreCase))
            || modelBuilder.Model.FindAnnotation("Relational:MaxIdentifierLength")?.Value is 64);
        var binaryCollation = sqlServer ? "Latin1_General_100_BIN2" : mySql ? "utf8mb4_bin" : null;

        EntityTypeBuilder<T> Table<T>(string name) where T : class
        {
            var entity = modelBuilder.Entity<T>();
            entity.ToTable(prefix + name, schema);
            return entity;
        }

        var jobs = Table<JobRow>("jobs");
        jobs.HasKey(j => j.Id);
        jobs.Property(j => j.Id).HasMaxLength(32);
        jobs.Property(j => j.JobName).HasMaxLength(200);
        jobs.Property(j => j.Queue).HasMaxLength(100);
        jobs.Property(j => j.NodeId).HasMaxLength(200);
        jobs.Property(j => j.IdempotencyKey).HasMaxLength(200);
        jobs.Property(j => j.OccurrenceKey).HasMaxLength(400);
        jobs.Property(j => j.RecurringJobName).HasMaxLength(200);
        jobs.Property(j => j.ConcurrencyKey).HasMaxLength(200);
        jobs.Property(j => j.Tenant).HasMaxLength(200);
        jobs.Property(j => j.ErrorCode).HasMaxLength(100);
        jobs.HasIndex(j => j.OccurrenceKey).IsUnique();
        jobs.HasIndex(j => new { j.State, j.Queue, j.DueAt, j.Id }); // claims: one index range per state, already in claim order
        jobs.HasIndex(j => new { j.State, j.Queue, j.Tenant, j.DueAt, j.Id }); // claims in a queue with tenants: one range per tenant
        jobs.HasIndex(j => new { j.State, j.FinishedAt });
        jobs.HasIndex(j => new { j.NodeId, j.State });
        jobs.HasIndex(j => new { j.JobName, j.CreatedAt });
        jobs.HasIndex(j => new { j.RecurringJobName, j.State });
        jobs.HasIndex(j => j.CreatedAt);
        jobs.HasIndex(j => j.FinishedAt); // the event stream: jobs finished since an instant

        var tags = Table<TagRow>("job_tags");
        tags.HasKey(t => new { t.JobId, t.Key });
        tags.Property(t => t.JobId).HasMaxLength(32);
        tags.Property(t => t.Key).HasMaxLength(64);
        tags.Property(t => t.Value).HasMaxLength(200);
        if (binaryCollation is not null)
        {
            foreach (var column in new[] { tags.Property(t => t.Key), tags.Property(t => t.Value) })
            {
                column.UseCollation(binaryCollation);
                if (mySql)
                {
                    column.HasAnnotation("MySQL:Collation", binaryCollation); // Oracle's MySQL provider reads its own annotation, not the relational one
                }
            }
        }
        tags.HasIndex(t => new { t.Key, t.Value, t.JobId }); // tag searches: one index range per pair

        var attempts = Table<AttemptRow>("attempts");
        attempts.HasKey(a => new { a.JobId, a.Number });
        attempts.Property(a => a.JobId).HasMaxLength(32);
        attempts.Property(a => a.NodeId).HasMaxLength(200);
        attempts.Property(a => a.ErrorCode).HasMaxLength(100);
        attempts.HasIndex(a => a.StartedAt); // the event stream: attempts started or ended since an instant
        attempts.HasIndex(a => a.FinishedAt);

        var idempotency = Table<IdempotencyRow>("idempotency_keys");
        idempotency.HasKey(i => new { i.JobName, i.Key });
        idempotency.Property(i => i.JobName).HasMaxLength(200);
        idempotency.Property(i => i.Key).HasMaxLength(200);
        idempotency.Property(i => i.JobId).HasMaxLength(32);
        idempotency.HasIndex(i => i.JobId);

        var nodes = Table<NodeRow>("nodes");
        nodes.HasKey(n => n.NodeId);
        nodes.Property(n => n.NodeId).HasMaxLength(200);

        var recurring = Table<RecurringJobRow>("recurring_jobs");
        recurring.HasKey(r => r.Name);
        recurring.Property(r => r.Name).HasMaxLength(200);
        recurring.Property(r => r.JobName).HasMaxLength(200);
        recurring.Property(r => r.SeedFingerprint).HasMaxLength(400);
        recurring.Property(r => r.PausedBy).HasMaxLength(200);
        recurring.Property(r => r.Cron).HasMaxLength(200);
        recurring.Property(r => r.CodeCron).HasMaxLength(200);
        recurring.Property(r => r.TimeZone).HasMaxLength(100);
        recurring.Property(r => r.CodeTimeZone).HasMaxLength(100);
        recurring.Property(r => r.UpdatedBy).HasMaxLength(200);
        recurring.Property(r => r.PauseReason).HasMaxLength(500);
        recurring.HasIndex(r => new { r.IsPaused, r.NextDueAt }); // the due recurring jobs
        recurring.HasIndex(r => r.PendingSince); // the occurrences claimed and not stored yet

        var logs = Table<LogRow>("logs");
        logs.HasKey(l => l.Id);
        logs.Property(l => l.JobId).HasMaxLength(32);
        logs.Property(l => l.Category).HasMaxLength(400);
        logs.HasIndex(l => new { l.JobId, l.Attempt });

        var audit = Table<AuditRow>("audit");
        audit.HasKey(a => a.Id);
        audit.Property(a => a.Id).HasMaxLength(32);
        audit.Property(a => a.Actor).HasMaxLength(200);
        audit.Property(a => a.Source).HasMaxLength(50);
        audit.Property(a => a.Action).HasMaxLength(200);
        audit.Property(a => a.Target).HasMaxLength(200);
        audit.HasIndex(a => a.Timestamp);
        audit.HasIndex(a => new { a.Target, a.Timestamp });

        var values = Table<ValueRow>("values");
        values.HasKey(v => new { v.Scope, v.Key });
        values.Property(v => v.Scope).HasMaxLength(200);
        values.Property(v => v.Key).HasMaxLength(200);

        var approvals = Table<ApprovalRow>("approvals");
        approvals.HasKey(a => a.Id);
        approvals.Property(a => a.Id).ValueGeneratedNever();
        approvals.HasIndex(a => new { a.State, a.Id });

        var counters = Table<CounterRow>("counters");
        counters.HasKey(c => c.Key);
        counters.Property(c => c.Key).HasMaxLength(400);

        var tenants = Table<TenantRow>("tenants");
        tenants.HasKey(t => new { t.Queue, t.Tenant });
        tenants.Property(t => t.Queue).HasMaxLength(100);
        tenants.Property(t => t.Tenant).HasMaxLength(200);

        var locks = Table<LockRow>("locks");
        locks.HasKey(l => l.Name);
        locks.Property(l => l.Name).HasMaxLength(250); // a job name with a concurrency limit, or "recurring/" and a recurring job's name

        return modelBuilder;
    }
}
