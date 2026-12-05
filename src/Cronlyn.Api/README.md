# Cronlyn.Api

Exposes Cronlyn's operations over plain HTTP and JSON, for scripts, CI pipelines, other languages and internal tools: list, enqueue, update, retry, cancel and delete jobs, pause queues and recurring jobs, read health, approvals and the audit log. It has the permissions, rules per job, dry runs, approvals, change cap, audit log and error codes of the dashboard and the MCP server, an OpenAPI document, and it works in NativeAOT apps. It also holds Cronlyn's API keys, which the MCP endpoint accepts too.

```bash
dotnet add package Cronlyn.Api --prerelease
```

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddApi();
    cronlyn.AddSecurity(s =>
    {
        s.AddApiKeys(builder.Configuration.GetSection("Cronlyn:ApiKeys")); // name, SHA-256 hash, permissions
        s.ExposeJobs("generate-pdf"); // the job types remote callers may enqueue
    });
});

var app = builder.Build();
app.MapCronlynApi(); // /cronlyn/api/v1/...
```

```bash
curl -X POST https://jobs.example.com/cronlyn/api/v1/jobs/{id}/retry \
  -H "X-Api-Key: $CRONLYN_KEY" -H "Content-Type: application/json" -d '{}'
```

Docs: [HTTP API](https://atypical-consulting.github.io/Cronlyn/docs/api.html), [Security](https://atypical-consulting.github.io/Cronlyn/docs/security.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
