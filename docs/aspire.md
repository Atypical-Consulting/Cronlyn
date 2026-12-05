# Aspire

[Aspire](https://aspire.dev) runs your app's projects and their resources from an AppHost, and shows their logs, traces and metrics in the Aspire dashboard. Cronlyn fits in with two small changes: a link to the Cronlyn dashboard in the AppHost, and Cronlyn's telemetry in your service defaults.

## Link the Cronlyn dashboard

Add `Cronlyn.Aspire.Hosting` to the AppHost project only. The projects that run Cronlyn never reference it.

```bash
dotnet add package Cronlyn.Aspire.Hosting
```

```csharp
using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

builder.AddProject<Projects.Worker>("worker")
    .WithCronlynDashboard();

builder.Build().Run();
```

`WithCronlynDashboard()` adds a "Cronlyn dashboard" link to the resource in the Aspire dashboard, for each of its HTTP and HTTPS endpoints: the endpoint's address followed by `/cronlyn`. If the app maps the dashboard elsewhere (`app.MapCronlynDashboard("/ops/jobs")`), pass the same path: `.WithCronlynDashboard("/ops/jobs")`.

The link opens the dashboard; it does not sign you in. Without `cronlyn.AddSecurity`, the dashboard accepts local requests only, which is what the Aspire dashboard opens on your machine. See [Dashboard](dashboard.md) and [Security](security.md).

Storage is your app's choice as usual: a database or a Redis resource of the AppHost, passed with `WithReference`, whose connection string the worker reads (`cronlyn.UseRedis(builder.Configuration.GetConnectionString("cronlyn")!)`). See [Storage and clustering](storage-and-clustering.md).

## Send Cronlyn's telemetry to the Aspire dashboard

Cronlyn writes its traces and metrics with an `ActivitySource` and a `Meter` named `Cronlyn` (see [Observability](observability.md)). The `ServiceDefaults` project of an Aspire solution already exports telemetry to the Aspire dashboard; add the two names where it configures OpenTelemetry:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource("Cronlyn"))
    .WithMetrics(metrics => metrics.AddMeter("Cronlyn"));
```

Each job execution then shows up as a span under the request or job that enqueued it, and `cronlyn.jobs.executed`, `cronlyn.jobs.failed`, `cronlyn.jobs.duration` and `cronlyn.queue.depth` appear among the worker's metrics. The `ILogger` lines your jobs write go to the Aspire dashboard's structured logs with the `JobId`, `JobName` and `Attempt` scope properties.

No Cronlyn package is needed for this part: a package would only hold these two lines.
