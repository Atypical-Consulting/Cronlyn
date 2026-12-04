# Cronlyn.Dashboard

A real-time Blazor dashboard for Cronlyn, free and open source. Operators see every job, retry or cancel it, and follow executions, logs and progress live. It uses your application's authentication and authorization policies; until you set one, it only answers requests from the local machine. It runs on Blazor Server, which is not NativeAOT-compatible: an AOT app hosts the dashboard in a separate process on the same storage.

```bash
dotnet add package Cronlyn.Dashboard --prerelease
```

```csharp
builder.Services.AddCronlynDashboard();

var app = builder.Build();
app.MapCronlynDashboard(dashboard =>
{
    dashboard.AdminPolicy = "CronlynAdmin";
    dashboard.ViewerPolicy = "CronlynViewer";
});
```

The dashboard answers at `/cronlyn`. A project with no `.razor` file of its own needs `<RequiresAspNetWebAssets>true</RequiresAspNetWebAssets>` in its project file.

Docs: [Dashboard](https://atypical-consulting.github.io/Cronlyn/docs/dashboard.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
