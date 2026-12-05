# Alerts

Cronlyn tells your team's chat when a job keeps failing, misses its deadline or runs too long, and again when it recovers: one message when a problem starts, one when it ends, never one per attempt. It posts to Slack, Microsoft Teams or any HTTPS endpoint through incoming webhooks, with no SDK and no extra package.

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.Alerts(alerts =>
    {
        alerts.AddSlack("ops", builder.Configuration["Alerts:Slack"]!);
        alerts.AddTeams("oncall", builder.Configuration["Alerts:Teams"]!);
        alerts.DefaultChannels = ["ops"];
    });

    cronlyn.AddSyncInvoicesJob();                                       // alerts "ops" on its first dead letter
    cronlyn.AddImportCatalogJob(job => job.SlowAfter = TimeSpan.FromMinutes(30));
    cronlyn.AddImportRatesJob(job =>
    {
        job.RequireSuccessBy(new TimeOnly(7, 0), "Europe/Brussels", grace: TimeSpan.FromMinutes(15));
        job.AlertChannels = ["oncall"];
    });
});
```

## Incidents

A job's conditions open **incidents**. An incident sends one message to the job's channels when it opens, and one when it recovers. While it is open, nothing more is sent for it.

| Incident | Opens when | Recovers when | Set with |
| --- | --- | --- | --- |
| `Failing` | The job's last `FailingAfter` finished executions (succeeded or dead-lettered, newest by creation time) are all dead-lettered | An execution of the job succeeds | `job.FailingAfter`: 1 by default, so the first dead letter opens it |
| `Slow` | An execution has been running longer than `SlowAfter` | That execution ends, whatever its outcome | `job.SlowAfter`: none by default |
| `MissedDeadline` | At the deadline plus the grace, in the time zone, the job has not succeeded since the previous day's deadline | The job succeeds | `job.RequireSuccessBy(deadline, timeZone, grace)` |
| `NoRecentSuccess` | The job's last success is older than the window | The job succeeds | `job.RequireSuccessWithin(window)` |

```csharp
cronlyn.AddSyncInvoicesJob(job => job.FailingAfter = 3);   // 3 dead-lettered executions in a row
```

`FailingAfter` counts executions, not attempts: an execution that fails twice and then succeeds on a retry never opens an incident. A timed-out attempt is a failed attempt: when it dead-letters the job, the `Failing` message says it timed out, and a run that takes too long opens `Slow` before any [timeout](execution.md#timeouts) stops it.

`MissedDeadline` and `NoRecentSuccess` are the rules of the [per-job health check](observability.md#per-job-health): `cronlyn-job:<name>` reports `Unhealthy` exactly while one of them is open, whether or not the job alerts anyone. `RequireSuccessBy` registers that check, as `RequireSuccessWithin` does.

### A daily deadline

```csharp
cronlyn.AddImportRatesJob(job => job.RequireSuccessBy(new TimeOnly(7, 0), "Europe/Brussels", grace: TimeSpan.FromMinutes(15)));
```

`import-rates` must succeed every day before 07:00 in Brussels. If it has not succeeded since the previous day's 07:00 by 07:15 (the grace), a `MissedDeadline` incident opens; a success afterwards recovers it. The deadline follows the time zone through daylight saving time, as [cron schedules](scheduling.md#time-zones-and-daylight-saving-time) do. Without a time zone it is UTC; without a grace there is none. The job does not need a schedule: a job that another system enqueues can have a deadline too.

## Channels

| Channel | Register with | Posts |
| --- | --- | --- |
| Slack | `alerts.AddSlack(name, webhookUrl)` | A message (`{"text": ...}`) to a Slack [incoming webhook](https://api.slack.com/messaging/webhooks) |
| Microsoft Teams | `alerts.AddTeams(name, webhookUrl)` | An Adaptive Card to a Teams [Workflows webhook](https://support.microsoft.com/office/create-incoming-webhooks-with-workflows-for-microsoft-teams-8ae491c7-0394-4861-ba59-055e33f75498) |
| Webhook | `alerts.AddWebhook(name, url, signingSecret)` | A JSON body to any HTTPS endpoint |

Each message names the job, the incident, when it opened, and the last error (type and [redacted](mcp.md#secret-redaction) message) or the limit that was passed. Set `alerts.DashboardUrl` to your dashboard's public address, for example `https://ops.example.com/cronlyn`, and each message links the job's page.

A webhook channel posts this body, with `event` = `opened`, `recovered` or `test`:

```json
{
  "event": "opened",
  "incidentId": "sync-invoices:failing:none",
  "kind": "Failing",
  "jobName": "sync-invoices",
  "jobId": "0193a5f2c7d84e2b9f1a6c3d5e7f9a1b",
  "openedAt": "2026-12-04T10:00:12Z",
  "recoveredAt": null,
  "message": "sync-invoices is failing: its last execution was dead-lettered (System.Net.Http.HttpRequestException: Connection refused).",
  "url": "https://ops.example.com/cronlyn/jobs/sync-invoices",
  "sentAt": "2026-12-04T10:00:12Z"
}
```

With a `signingSecret`, each post carries `X-Cronlyn-Signature: sha256=<hex HMAC-SHA256 of the body>`: compute it with the same secret on your side and compare, in constant time, before you trust the post.

## Which jobs alert

A job sends its incidents to `job.AlertChannels`, or to `alerts.DefaultChannels` when it does not set them:

```csharp
cronlyn.AddChargeOrderJob(job => job.AlertChannels = ["billing"]);   // instead of the default channels
cronlyn.AddHeartbeatJob(job => job.AlertChannels = []);              // never alerts
```

A job with no channel is not watched at all: alerts cost nothing until you use them. A channel name that was never registered fails the start of the application, with a message naming it.

## Delivery

- **Checked every 15 seconds** by every node, for the jobs in its code, from what the storage holds. A message goes out at most 15 seconds after its condition is met. Client-mode applications check nothing.
- **One message per incident and channel**, however many nodes run. The nodes agree through the storage: the first to see an incident sends it, the others do not.
- **Retried when the channel refuses it.** A post that fails (an HTTP error, no answer within 10 seconds) is logged as `AlertNotSent` (warning, with the channel's name and the HTTP status) and posted again every 2 minutes, by whichever node takes the turn, for 1 hour. A duplicate is possible only if a node posts and stops before it records that the post succeeded.
- `cronlyn.alerts.sent` and `cronlyn.alerts.failed` count the posts per channel; see [Observability](observability.md#metrics).

## Send a test alert

```csharp
await alerts.SendTestAsync("ops");   // AlertService, from DI
```

`AlertService.SendTestAsync` posts a test message to the channel at once and throws a `CronlynException` with code `CRN-ALERT-FAILED` when the channel refuses it, naming the channel and the HTTP status. It is recorded in the audit log as `send-test-alert`, with the channel's name as its target. The dashboard's Alerts panel has a **Send test alert** button for users with `jobs:write`. `AlertService.Channels` lists the channels by name and type, and `GetOpenIncidentsAsync` the open incidents.

## Webhook URLs are secrets

A Slack or Teams webhook URL carries its secret in its path: anyone who has it can post to your channel. Read it from configuration or a secret store, never from source code. Cronlyn keeps webhook URLs and signing secrets in memory only: they are never stored, logged, shown in the dashboard (channels appear by name and type), written to the audit log or put in an exception message. The [secret redactor](mcp.md#secret-redaction) also recognizes Slack and Teams webhook URLs, so one written in a job's log is redacted too.

A webhook URL must use HTTPS. Plain `http://` is accepted only for `localhost` and loopback addresses, for a receiver on your machine; any other fails the start of the application.
