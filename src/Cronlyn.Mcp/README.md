# Cronlyn.Mcp

Exposes Cronlyn as an MCP (Model Context Protocol) server, so an agent (Claude, Copilot, your own) can list jobs, check their status, diagnose a failure, and schedule or retry a job, within limits you set. The endpoint requires an authenticated caller. Every action that changes something needs a permission, can be simulated first with a dry run, and is recorded in the audit log. Secrets are redacted from what the agent sees.

```bash
dotnet add package Cronlyn.Mcp --prerelease
```

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddMcp(mcp =>
    {
        mcp.ExposeJobs("send-reminder", "generate-report");
        mcp.GrantWrite(policy: "CronlynOperator");
        mcp.GrantDelete(policy: "CronlynAdmin");
    });
});

var app = builder.Build();
app.MapCronlynMcp(); // /cronlyn/mcp
```

Docs: [MCP server](https://atypical-consulting.github.io/Cronlyn/docs/mcp.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
