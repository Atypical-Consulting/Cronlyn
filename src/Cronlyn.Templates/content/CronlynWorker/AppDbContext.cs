using Microsoft.EntityFrameworkCore;

namespace CronlynWorker;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
#if (UseSqlite || UseMySql)
        // The Cronlyn tables. This provider has no schemas, so they are prefixed with cronlyn_.
#else
        // The Cronlyn tables, in the cronlyn schema.
#endif
        modelBuilder.ApplyCronlynConfiguration();
    }
}
