# Cronlyn.Aspire.Hosting

Aspire hosting integration for Cronlyn. Reference it from the AppHost only: it adds a "Cronlyn dashboard" link to a project in the Aspire dashboard.

```bash
dotnet add package Cronlyn.Aspire.Hosting --prerelease
```

```csharp
using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);
builder.AddProject<Projects.Worker>("worker").WithCronlynDashboard();
builder.Build().Run();
```

The link is each HTTP and HTTPS endpoint of the resource followed by `/cronlyn`; pass the path the app maps the dashboard at if it differs. To see Cronlyn's traces and metrics in the Aspire dashboard, add `tracing.AddSource("Cronlyn")` and `metrics.AddMeter("Cronlyn")` to your ServiceDefaults.

Docs: [Aspire](https://atypical-consulting.github.io/Cronlyn/docs/aspire.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
