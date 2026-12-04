using Microsoft.EntityFrameworkCore;

namespace CronlynWorker;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // The Cronlyn tables. SQLite has no schemas, so they are prefixed with cronlyn_.
        modelBuilder.ApplyCronlynConfiguration();
    }
}
