using Microsoft.EntityFrameworkCore;

namespace Cronlyn.Demo;

public sealed class DemoDbContext(DbContextOptions<DemoDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // The Cronlyn tables: schema "cronlyn" on PostgreSQL, prefix cronlyn_ on SQLite (no schemas).
        modelBuilder.ApplyCronlynConfiguration();
    }
}
