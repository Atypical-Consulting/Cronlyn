# Cronlyn.Dashboard

A real-time Blazor dashboard for Cronlyn, free and open source. Operators see every job, retry or cancel it, and follow executions, logs and progress live. It uses your application's authentication and the permissions you map in `cronlyn.AddSecurity` (the same model as the MCP server), with an optional OpenID Connect sign-in preset; until you configure it, it only answers requests from the local machine. It runs on Blazor Server, which is not NativeAOT-compatible: an AOT app hosts the dashboard in a separate process on the same storage.

```bash
dotnet add package Cronlyn.Dashboard --prerelease
```

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddDashboard();
    cronlyn.AddSecurity(s =>
    {
        s.MapRole("ops-admin", CronlynPermissions.All);
        s.MapRole("ops-viewer", CronlynPermissions.JobsRead | CronlynPermissions.AuditRead);
    });
});

var app = builder.Build();
app.MapCronlynDashboard();
```

The dashboard answers at `/cronlyn`. `app.MapCronlynDashboard(o => ...)` adds your stylesheets, which override its `--cr-*` colour tokens, and opens it in the light or dark theme your application stored ([your colours and theme](https://atypical-consulting.github.io/Cronlyn/docs/dashboard.html#your-colours-and-theme)). Its factory floor (`/cronlyn/floor`) draws the queues, workers, shipped jobs and dead letters in 3D with [three.js](https://threejs.org) 0.160.0, which ships inside the package under its MIT licence (`wwwroot/vendor/three/LICENSE`), or as a 2D plan without WebGL. A project with no `.razor` file of its own needs `<RequiresAspNetWebAssets>true</RequiresAspNetWebAssets>` in its project file.

Docs: [Dashboard](https://atypical-consulting.github.io/Cronlyn/docs/dashboard.html), [Security](https://atypical-consulting.github.io/Cronlyn/docs/security.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
