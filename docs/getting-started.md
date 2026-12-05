# Getting started

This page takes an ASP.NET Core app on .NET 10 or .NET 11 from nothing to a running job, a recurring job and the dashboard, with PostgreSQL storage.

Prefer a ready-made project? The template creates a worker with a sample recurring job, SQLite storage, the dashboard and the MCP server:

```bash
dotnet new install Cronlyn.Templates
dotnet new cronlyn-worker -n Acme.Jobs --storage postgres
cd Acme.Jobs
dotnet run
```

The project targets .NET 11; add `-f net10.0` for .NET 10.

`--storage` also takes `sqlite` (the default), `sqlserver`, `mysql`, `redis` and `inmemory`; `--ai` adds an LLM job. Add jobs with `dotnet new cronlyn-job -n SendWelcomeEmail` and `dotnet new cronlyn-llm-job -n SummarizeTicket`. Every option is in [Reference](reference.md#project-and-item-templates).

## 1. Install

```bash
dotnet add package Cronlyn
dotnet add package Cronlyn.EntityFrameworkCore
dotnet add package Cronlyn.Dashboard
dotnet add package Npgsql.EntityFrameworkCore.PostgreSQL
dotnet add package Microsoft.EntityFrameworkCore.Design
```

The dashboard needs Blazor's script. If your app has no `.razor` file of its own, add `<RequiresAspNetWebAssets>true</RequiresAspNetWebAssets>` to the `PropertyGroup` of its project file; see [Dashboard](dashboard.md#hosting).

## 2. Add the Cronlyn tables to your DbContext

```csharp
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyCronlynConfiguration();
    }
}
```

```bash
dotnet ef migrations add AddCronlyn
dotnet ef database update
```

The migration creates the Cronlyn tables in the `cronlyn` schema.

## 3. Write a job

A job is a class with the `[CronlynJob]` attribute. The name is its stable identity in storage, the dashboard and the MCP server.

```csharp
public sealed record WelcomeEmailPayload(int UserId);

[CronlynJob("send-welcome-email")]
public sealed class SendWelcomeEmail(IEmailSender email) : IJob<WelcomeEmailPayload>
{
    public Task ExecuteAsync(WelcomeEmailPayload payload, JobContext context, CancellationToken cancellationToken)
        => email.SendWelcomeAsync(payload.UserId, cancellationToken);
}
```

At compile time the source generator creates an `AddSendWelcomeEmailJob()` method for this job. Nothing is discovered by reflection at startup.

## 4. Register Cronlyn and enqueue

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContextPool<AppDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("app")));
builder.Services.AddScoped<IEmailSender, SmtpEmailSender>();

builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseEntityFrameworkCore<AppDbContext>();
    cronlyn.AddSendWelcomeEmailJob();
    cronlyn.AddDashboard();
});

var app = builder.Build();

app.MapCronlynDashboard();

app.MapPost("/users/{id:int}/welcome", async (int id, IJobScheduler jobs) =>
{
    JobId jobId = await jobs.EnqueueAsync<SendWelcomeEmail>(new WelcomeEmailPayload(id));
    return Results.Accepted(value: jobId);
});

app.Run();
```

`EnqueueAsync` stores the job and returns its id. The job runs as soon as a worker is free.

`AddDbContextPool` reuses DbContext instances instead of building one per request, which makes each enqueue cheaper. `AddDbContext` works too; see [Register the DbContext](storage-and-clustering.md#register-the-dbcontext) for when pooling is allowed.

## 5. Add a recurring job

A job with no payload implements `IJob`:

```csharp
[CronlynJob("nightly-report")]
public sealed class NightlyReport(ReportService reports) : IJob
{
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
        => reports.BuildAsync(cancellationToken);
}
```

```csharp
cronlyn.AddNightlyReportJob(job => job.RunOn("0 2 * * *", timeZone: "Europe/Brussels"));
```

It runs every night at 02:00 Brussels time, once per occurrence even with several nodes. Daylight saving time changes are handled; see [Scheduling](scheduling.md#time-zones-and-daylight-saving-time).

## 6. Open the dashboard

Browse to `/cronlyn`. Until you configure `cronlyn.AddSecurity`, the dashboard only answers requests from the local machine. Protect it before you deploy; see [Security](security.md).

## Next steps

- [Retries, timeouts and concurrency limits](execution.md)
- [Traces and metrics](observability.md)
- [LLM jobs](llm-jobs.md) and the [MCP server](mcp.md)
