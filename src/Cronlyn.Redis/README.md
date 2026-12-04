# Cronlyn.Redis

Stores Cronlyn jobs in Redis, through StackExchange.Redis. Jobs survive a restart, and several instances coordinate through Redis with no extra server. Redis shares no transaction with your database: to enqueue in the same transaction as your data, use `Cronlyn.EntityFrameworkCore`.

```bash
dotnet add package Cronlyn.Redis --prerelease
```

```csharp
builder.Services.AddCronlyn(cronlyn => cronlyn.UseRedis("localhost:6379"));
```

Any StackExchange.Redis configuration works: a Redis Cluster (`"redis-1:6379,redis-2:6379,redis-3:6379"`), Sentinel (`"sentinel-1:26379,serviceName=mymaster"`), TLS and a password (`"cache.example.com:6380,ssl=true,password=..."`), or `ConfigurationOptions` built in code. Every key carries the `{cronlyn}` hash tag, so the Lua scripts run on a cluster.

Docs: [Storage and clustering](https://atypical-consulting.github.io/Cronlyn/docs/storage-and-clustering.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
