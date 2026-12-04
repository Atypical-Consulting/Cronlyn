# Dashboard

`Cronlyn.Dashboard` is a real-time Blazor dashboard, included in the open-source package. Operators see every job, retry or cancel it, and follow executions live, without writing code.

```csharp
builder.Services.AddCronlynDashboard();

var app = builder.Build();
app.MapCronlynDashboard(dashboard =>
{
    dashboard.AdminPolicy = "CronlynAdmin";
    dashboard.ViewerPolicy = "CronlynViewer";
});
```

The dashboard is mapped at `/cronlyn` by default; pass a path to change it.

## Authorization

The dashboard uses your application's authentication and authorization policies.

| Who | Access |
| --- | --- |
| A user who meets `AdminPolicy` | Everything: see, retry, cancel, delete, trigger, change schedules |
| A user who meets `ViewerPolicy` | Read only: job history, executions, logs, failure explanations, the audit log |
| Anyone else, for example an anonymous user | Denied |
| No policy configured | Requests from the local machine only; every remote request is denied |

Denied means the usual ASP.NET Core answer: a challenge for an anonymous user (HTTP 401 or a login redirect, depending on your authentication scheme), HTTP 403 for anyone else.

"Local" means the connection comes from a loopback address. Behind a reverse proxy on the same machine, every request looks local: set a policy before you deploy.

For a viewer, every action that changes a job (retry, cancel, delete, trigger, pause, resume, change schedule) is hidden **and** refused by the server, so calling it directly does not work either.

## Live activity

When a job starts, succeeds or fails, the dashboard shows the new state without a page reload. An open page reads the storage again every second, so it also shows jobs run by other nodes or by another app.

## Search and filter

The executions list has a search form: job name, state, queue and a creation time range (`from` inclusive, `to` exclusive). The criteria combine, and the name and queue match exactly. The filter is the page's query string, for example `/cronlyn?name=import-catalog&state=Enqueued&queue=bulk&from=2026-12-04T09:00&to=2026-12-04T10:00`, so a filtered list is a link you can share: a viewer who opens it sees the same executions. Times without an offset are UTC. The list shows 50 executions a page, with an **Older** link to the next page.

When the filter's state is `DeadLettered`, an admin also sees **Retry all**: it replays every dead-lettered job that matches the filter, not only the page shown, through `IJobScheduler.RetryManyAsync` (see [Execution](execution.md#replay-dead-lettered-jobs-in-bulk)). Each replay is recorded in the audit log with the operator's identity.

## Audit log

The audit page, at `<dashboard path>/audit`, lists the audit log newest first: every action taken from code, the dashboard or the MCP server, with its time, the actor's identity, the source (`code`, `dashboard` or `mcp`), the action, the target, the result and the arguments. It shows 50 entries a page, with an **Older** link to the next page.

It has the same kind of filter as the executions list, also carried by the query string: actor, source, action, target and a time range, for example `/cronlyn/audit?actor=alice@example.com&source=dashboard`. Actor, source, action and target match exactly.

Viewers can read it. Secrets in the arguments and results (passwords, keys and tokens in connection strings, headers or JSON) are replaced by `[REDACTED]` with the same redactor as failure explanations before the page is rendered.

## Logs and progress

Open a running execution to see its `ILogger` lines and its progress (reported with `await context.ReportProgressAsync(40)`) as they happen.

## Actions

- **Retry** a dead-lettered job: a new attempt is enqueued. **Retry all** replays every dead-lettered job that matches the filter; see [Search and filter](#search-and-filter).
- **Cancel** a running or waiting job.
- **Delete** a job.
- **Trigger** a recurring job now, **pause** or **resume** it, or **change its schedule**; see [Scheduling](scheduling.md#manage-recurring-jobs-at-runtime).
- **Approve or reject** an approval request (v2): an agent's destructive call, see [MCP server](mcp.md#human-approval-for-destructive-actions-v2), or a workflow's approval step, see [Workflows](workflows.md#wait-for-human-approval). The approval list shows the pending requests, newest first, and each request has its page at `<dashboard path>/approvals/<id>`. Only a user in the request's approver role (`CronlynApprover` by default) sees the **Approve** and **Reject** buttons, with an optional comment, and the server refuses anyone else with `CRN-APPROVAL-FORBIDDEN`.
- **Explain** a failure, from a failed or dead-lettered execution's page: its summary, probable cause and suggested fixes, written by the registered `IFailureExplainer` (an LLM with `Cronlyn.AI`, rules otherwise, secrets redacted); see [Failure diagnosis](mcp.md#failure-diagnosis). It changes nothing, so viewers can use it too.

Every action that changes a job is recorded in the audit log with the operator's identity; see [Audit log](#audit-log).

## Hosting

The dashboard runs on Blazor Server, which is not compatible with NativeAOT. It serves Blazor's script and its stylesheet below its own path, from the app's static web assets: host it in a project that uses the `Microsoft.NET.Sdk.Web` SDK. If that project has no `.razor` file of its own, add `<RequiresAspNetWebAssets>true</RequiresAspNetWebAssets>` to its `PropertyGroup`, or Blazor's script is not part of the app and the dashboard never becomes interactive. ASP.NET Core serves static web assets from the build output only in the `Development` environment, and from the published output otherwise: a `dotnet run` in `Production` gets a dashboard without its stylesheet that never becomes interactive. To use it with an AOT app, host the dashboard in a separate, non-AOT app that points at the same storage.
