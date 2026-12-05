# Cronlyn.Scripts

Python and Node.js scripts as Cronlyn jobs, one supervised process per execution. A script gets what every job gets: retries, timeouts, cancellation, schedules and calendars, alerts, the dashboard, the MCP server and the HTTP API. A Python script runs with `uv run --script` by default, so it declares its own dependencies inline (PEP 723); a Node.js script runs with `node` and resolves its packages from the `node_modules` installed at deploy (`npm ci`).

```bash
dotnet add package Cronlyn.Scripts --prerelease
```

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddPython();
    cronlyn.AddPythonJob("risk-report", "jobs/risk_report.py", job =>
    {
        job.RunOn("0 18 * * 1-5", "Europe/Brussels");
        job.Timeout = TimeSpan.FromMinutes(20);
    });

    cronlyn.AddNodeJs();
    cronlyn.AddNodeJsJob("sync-crm", "jobs/sync-crm.mjs", job => job.RunOn("*/15 * * * *"));
});
```

The script reads the job's payload as JSON on standard input, each line it prints becomes an execution log line, its exit code decides the outcome, and it can write a run report to the file named by `CRONLYN_REPORT`. On a timeout, a cancellation or a shutdown it receives `SIGTERM`, then its process tree is killed.

Docs: [Python jobs](https://atypical-consulting.github.io/Cronlyn/docs/python-jobs.html), [Node.js jobs](https://atypical-consulting.github.io/Cronlyn/docs/node-jobs.html). Source and issues: [github.com/Atypical-Consulting/Cronlyn](https://github.com/Atypical-Consulting/Cronlyn). MIT.
