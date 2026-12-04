# Cronlyn.Redis

Stores Cronlyn jobs in Redis, through StackExchange.Redis. Jobs survive a restart, and several instances coordinate through Redis with no extra server. Redis shares no transaction with your database: to enqueue in the same transaction as your data, use `Cronlyn.EntityFrameworkCore`.

```bash
dotnet add package Cronlyn.Redis --prerelease
```

```csharp
builder.Services.AddCronlyn(cronlyn => cronlyn.UseRedis("localhost:6379"));
```

Docs: [Storage and clustering](https://atypical-consulting.github.io/Cronlyn/docs/storage-and-clustering.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
