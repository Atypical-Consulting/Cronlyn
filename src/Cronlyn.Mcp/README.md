# Cronlyn.Mcp

Exposes Cronlyn as an MCP (Model Context Protocol) server, so an agent (Claude, Copilot, your own) can list jobs, check their status, diagnose a failure, and schedule or retry a job, within limits you set. The endpoint requires an authenticated caller: your app's own scheme, or an API key. Every action that changes something needs a permission, can be simulated first with a dry run, and is recorded in the audit log. Secrets are redacted from what the agent sees.

```bash
dotnet add package Cronlyn.Mcp --prerelease
```

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddMcp();
    cronlyn.AddSecurity(s =>
    {
        s.ExposeJobs("send-reminder", "generate-report"); // the job types agents may schedule
        s.MapScope("cronlyn.write", CronlynPermissions.JobsRead | CronlynPermissions.JobsWrite);
        s.AddApiKeys(builder.Configuration.GetSection("Cronlyn:ApiKeys")); // name, SHA-256 hash, permissions
    });
});

var app = builder.Build();
app.MapCronlynMcp(); // /cronlyn/mcp
```

Docs: [MCP server](https://atypical-consulting.github.io/Cronlyn/docs/mcp.html), [Security](https://atypical-consulting.github.io/Cronlyn/docs/security.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
