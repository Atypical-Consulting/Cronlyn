# Alerts

Cronlyn tells your team's chat when a job keeps failing, misses its deadline or runs too long, and again when it recovers: one message when a problem starts, one when it ends, never one per attempt. It posts to Slack, Microsoft Teams or any HTTPS endpoint through incoming webhooks, with no SDK and no extra package.

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddAlerts(alerts =>
    {
        alerts.AddSlack("ops", builder.Configuration["Alerts:Slack"]!);
        alerts.AddTeams("oncall", builder.Configuration["Alerts:Teams"]!);
        alerts.DefaultChannels = ["ops"];
    });

    cronlyn.AddSyncInvoicesJob();                                       // alerts "ops" on its first dead letter
    cronlyn.AddImportCatalogJob(job => job.SlowAfter = TimeSpan.FromMinutes(30));
    cronlyn.AddImportRatesJob(job =>
    {
        job.RequireSuccessBy("0 7 * * 1-5", "Europe/Brussels", grace: TimeSpan.FromMinutes(15));
        job.AlertChannels = ["oncall"];
    });
});
```

## What alerts

Alerts follow the scheduler's [health](observability.md#health-checks): four kinds of health item belong to a job, and a job with channels sends one message when such an item appears (`opened`) and one when it goes (`recovered`). While it stays, nothing more is sent for it. `IJobScheduler.GetHealthAsync`, the dashboard's Overview, the MCP tool `get_health` and the [per-job health check](observability.md#per-job-health) show the same items, whether or not the job alerts anyone.

| Health item | Appears when | Goes when | Set with |
| --- | --- | --- | --- |
| `Failing` | The job's last `FailingAfter` finished executions (succeeded or dead-lettered, newest by creation time) are all dead-lettered | An execution of the job succeeds | `job.FailingAfter`: 1 by default, so the first dead letter is enough |
| `Slow` | An execution has been running longer than `SlowAfter`; one item per execution | That execution ends, whatever its outcome | `job.SlowAfter`: none by default |
| `MissedDeadline` | At an occurrence of the deadline schedule plus the grace, in the time zone, the job has not succeeded since the previous occurrence | The job succeeds | `job.RequireSuccessBy(deadlineCron, timeZone, grace)` |
| `NoRecentSuccess` | The job's last success (or, before any, its first recurring job or execution) is older than the window | The job succeeds, or every recurring job of the job has ended | `job.RequireSuccessWithin(window)` |

```csharp
cronlyn.AddSyncInvoicesJob(job => job.FailingAfter = 3);   // 3 dead-lettered executions in a row
```

`FailingAfter` counts executions, not attempts: an execution that fails twice and then succeeds on a retry never alerts. A timed-out attempt is a failed attempt: when it dead-letters the job, the `Failing` message says it timed out, and a run that takes too long shows as `Slow` before any [timeout](execution.md#timeouts) stops it. A long failure streak stays one item, however long it lasts: dead-lettered jobs are never deleted by [retention](storage-and-clustering.md#retention).

`Failing` differs from the `DeadLettered` health item: `DeadLettered` says dead-lettered jobs of that name wait in the storage, even after later successes; `Failing` says the job is failing now.

### A deadline

```csharp
cronlyn.AddImportRatesJob(job => job.RequireSuccessBy("0 7 * * 1-5", "Europe/Brussels", grace: TimeSpan.FromMinutes(15)));
```

`import-rates` must succeed before 07:00 in Brussels, Monday to Friday. If it has not succeeded since the previous occurrence by 07:15 (the grace), a `MissedDeadline` item appears and `cronlyn-job:import-rates` reports `Unhealthy`; a success afterwards clears both. The deadline schedule is a [cron expression](scheduling.md#cron-expressions), so the days it leaves out are never judged, and it follows the time zone through daylight saving time as [cron schedules](scheduling.md#time-zones-and-daylight-saving-time) do. Without a time zone it is UTC; without a grace there is none. The first deadline judged is the first one after the job was first registered, so a deploy at 07:10 is not reported late. The job does not need a schedule of its own: a job that another system enqueues can have a deadline too.

## Channels

| Channel | Register with | Posts |
| --- | --- | --- |
| Slack | `alerts.AddSlack(name, webhookUrl)` | A message (`{"text": ...}`) to a Slack [incoming webhook](https://api.slack.com/messaging/webhooks) |
| Microsoft Teams | `alerts.AddTeams(name, webhookUrl)` | An Adaptive Card to a Teams [Workflows webhook](https://support.microsoft.com/office/create-incoming-webhooks-with-workflows-for-microsoft-teams-8ae491c7-0394-4861-ba59-055e33f75498) |
| Webhook | `alerts.AddWebhook(name, url, signingSecret)` | A JSON body to any HTTPS endpoint |

Each message names the job, what is wrong, when it started, and the last error (type and [redacted](mcp.md#secret-redaction) message) or the limit that was passed. Set `alerts.DashboardUrl` to your dashboard's public address, for example `https://ops.example.com/cronlyn`, and each message links the job's page.

A webhook channel posts this body, with `event` = `opened`, `recovered` or `test`:

```json
{
  "event": "opened",
  "incidentId": "sync-invoices:failing:0193a5f2c7d84e2b9f1a6c3d5e7f9a1b",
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

`incidentId` is the same in the `opened` and the `recovered` post of one problem: use it to pair them. With a `signingSecret`, each post carries `X-Cronlyn-Signature: sha256=<lowercase hex HMAC-SHA256 of the body>`. On your side, compute it over the raw body with the same secret, compare in constant time, and reject a post whose `sentAt` is more than a few minutes old: `sentAt` is signed, so an old post replayed later fails that check.

## Which jobs alert

A job sends its messages to `job.AlertChannels`, or to `alerts.DefaultChannels` when it does not set them:

```csharp
cronlyn.AddChargeOrderJob(job => job.AlertChannels = ["billing"]);   // instead of the default channels
cronlyn.AddHeartbeatJob(job => job.AlertChannels = []);              // never alerts
```

A job with no channel sends nothing: its health items still show, and alerts cost nothing more. A channel name that was never registered fails the start of the application with a `CronlynException` `CRN-INVALID-REQUEST` naming the channel and the job.

## Delivery

- **When.** `Failing` is checked by the node that records a dead letter or a success, right after the storage confirmed it. `Slow` is a timer on the node that runs the execution, so a message goes out the moment the limit passes, and the node that ends the execution sends the recovery. The two deadline rules are checked every 15 seconds by every node, for the jobs in its code: a message goes out at most 15 seconds after the deadline or the window passes. Client-mode applications check nothing.
- **One message per problem and channel**, however many nodes run. The nodes claim each problem through the storage (a job's failing streak, its deadline, its window, one slow execution); the first to claim it sends, the others do not, even when they see different executions at that moment.
- **Retried when the channel refuses it.** A post that fails (an HTTP error, a redirect, no answer within 10 seconds) is logged as `AlertNotSent` (warning, with the channel's name and the HTTP status) and posted again by the same node every 2 minutes for 1 hour, then logged as `AlertDropped` (error). A post is lost if its node stops before it succeeds.
- **At most once.** A node that stops between recording an outcome and checking it misses that `Failing` check; the health item still appears, and a deadline rule catches a job that stays broken. A check that fails (the storage is unreachable) is logged as `AlertCheckFailed` (warning) and never changes the job's outcome.
- `cronlyn.alerts.sent` and `cronlyn.alerts.failed` count the posts per channel; see [Observability](observability.md#metrics).

## Send a test alert

```csharp
await alerts.SendTestAsync("ops");   // AlertService, from DI
```

`AlertService.SendTestAsync` posts a test message to the channel at once and throws a `CronlynException` with code `CRN-ALERT-FAILED` when the channel refuses it, naming the channel and the HTTP status, or saying it got no answer within 10 seconds. A channel name that was never registered throws `CRN-INVALID-REQUEST`. It is recorded in the audit log as `send-test-alert`, with the channel's name as its target. The dashboard's [Alerts page](dashboard.md#alerts) lists the channels by name and type and has a **Send test alert** button for users with `jobs:write`.

## Webhook URLs are secrets

A Slack or Teams webhook URL carries its secret in its path: anyone who has it can post to your channel. Read it from configuration or a secret store, never from source code. Cronlyn keeps webhook URLs and signing secrets in memory only: they are never stored, logged, shown in the dashboard (channels appear by name and type), written to the audit log or put in an exception message. The [secret redactor](mcp.md#secret-redaction) also recognizes Slack and Teams webhook URLs, so one written in a job's log is redacted too.

.NET's own HTTP client tracing records the URL of each request with its path, where the secret is. Cronlyn sends its posts outside any recorded trace, so with OpenTelemetry's default sampler (parent-based) no span holds a webhook URL. If you configure an always-on sampler for `System.Net.Http`, that guarantee is gone: filter Cronlyn's posts out, or keep that sampler parent-based.

A webhook URL must use HTTPS. Plain `http://` is accepted only for `localhost` and loopback addresses, for a receiver on your machine; any other fails the start of the application with `CRN-INVALID-REQUEST`. Cronlyn never follows a redirect from a webhook: a `3xx` answer is a failed post.
