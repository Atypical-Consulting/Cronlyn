# Cronlyn.EntityFrameworkCore

Stores Cronlyn jobs in your own EF Core DbContext, on PostgreSQL, SQL Server, SQLite or MySQL. Several instances coordinate through the database with no extra server. An `IJobScheduler` resolved from the same DI scope as your DbContext joins its transaction: if the transaction rolls back, no job exists.

```bash
dotnet add package Cronlyn.EntityFrameworkCore --prerelease
```

Add the Cronlyn tables to your model, then create a migration (`dotnet ef migrations add AddCronlyn`):

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyCronlynConfiguration();
    }
}
```

```csharp
builder.Services.AddCronlyn(cronlyn => cronlyn.UseEntityFrameworkCore<AppDbContext>());
```

Enqueue in the same transaction as your data:

```csharp
await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
db.Orders.Add(order);
await db.SaveChangesAsync(cancellationToken);
await jobs.EnqueueAsync<SendOrderConfirmation>(new OrderConfirmationPayload(order.Id), cancellationToken: cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Or, with no transaction, store the job with your data in one `SaveChanges`:

```csharp
db.Orders.Add(order);
await jobs.AddToDbContextAsync<SendOrderConfirmation>(new OrderConfirmationPayload(order.Id), cancellationToken: cancellationToken);
await db.SaveChangesAsync(cancellationToken);
```

`order.Id` must be a key your application creates: one the database generates is not known yet.

Docs: [Storage and clustering](https://atypical-consulting.github.io/Cronlyn/docs/storage-and-clustering.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
