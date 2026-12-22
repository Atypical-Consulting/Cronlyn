# Reference

For every public type and member of every package, with its signature and summary, see the [API reference](https://atypical-consulting.github.io/Cronlyn/api/), generated from `PublicAPI.Shipped.txt` and the XML documentation of the latest release.

## Errors

When Cronlyn refuses an input or fails an operation, it throws a `CronlynException` with a code from `CronlynErrorCodes` (the MCP server and the HTTP API return the same code, message and fix). An operation with nothing to do is not an error: it returns `false`, `null` or a result such as `CancelResult.AlreadyFinished`. Only a null or empty argument in code throws the usual `ArgumentException`. A `CronlynException` has:

| Member | Content |
| --- | --- |
| `Code` | A stable code, such as `CRN-SCHED-AMBIGUOUS`, safe to handle in code |
| `Message` | A message for humans |
| `Fix` | A suggested fix |
| `HelpLink` | `https://cronlyn.dev/errors/<code>` |

| Code | Raised when | Page |
| --- | --- | --- |
| `CRN-SCHED-AMBIGUOUS` | A natural-language schedule is ambiguous; the error proposes at least two alternatives | [Scheduling](scheduling.md#natural-language-schedules) |
| `CRN-SCHED-UNRECOGNIZED` | The rules do not recognize a natural-language schedule and no LLM is configured | [Scheduling](scheduling.md#natural-language-schedules) |
| `CRN-SCHED-INVALID` | A schedule, a recurring job name or a calendar name is invalid (the message names the property), or the dashboard is asked to change an interval schedule; nothing is stored; HTTP 400 | [Scheduling](scheduling.md#the-recurringschedule-record), [Dashboard](dashboard.md#actions) |
| `CRN-RECURRING-CONFLICT` | `AddOrUpdateRecurringAsync` (or `schedule_job`, `PUT /v1/recurring-jobs/{name}`) named a recurring job that belongs to another job; nothing changes; HTTP 409 | [Scheduling](scheduling.md#add-or-update) |
| `CRN-RECURRING-DECLARED` | `RemoveRecurringAsync` (or `remove_recurring_job`, `DELETE /v1/recurring-jobs/{name}`) named a recurring job declared in code or configuration; pause it or remove its declaration; HTTP 409 | [Scheduling](scheduling.md#list-and-remove) |
| `CRN-PAYLOAD-NO-MIGRATION` | A stored payload has no migration path to the current version | [Jobs](jobs.md#payload-versioning) |
| `CRN-LLM-INVALID-OUTPUT` | Every structured-output attempt was invalid; the job moves to `DeadLettered` | [LLM jobs](llm-jobs.md#invalid-structured-output) |
| `CRN-LLM-BUDGET-EXCEEDED` | An execution used its whole token budget; the job moves to `DeadLettered` | [LLM jobs](llm-jobs.md#token-budget-per-execution) |
| `CRN-LLM-RATE-LIMITED` | A job was throttled by the provider for more than 1 hour in total; the job moves to `DeadLettered` | [LLM jobs](llm-jobs.md#provider-rate-limits-http-429) |
| `CRN-LLM-TOOL-NOT-ALLOWED` | `AsAIFunction` was called on a job type not allowed as a tool (`job.AllowAsTool`); `CronlynErrorCodes.LlmToolNotAllowed` | [LLM jobs](llm-jobs.md#jobs-as-tools-for-an-llm) |
| `CRN-BACKFILL-RANGE` | A backfill's range ends in the future or before it starts, or holds more than 1000 occurrences; nothing is created | [Scheduling](scheduling.md#backfill-a-past-range) |
| `CRN-FORBIDDEN` | An MCP or API caller lacks the permission (the error names it), or acts on a job an `Authorize` rule refuses; audited; HTTP 403 | [Security](security.md#permissions) |
| `CRN-RATE-LIMITED` | An MCP or API caller made more changes this minute than `MaxChangesPerMinute` allows; nothing changes; audited; HTTP 429 | [MCP server](mcp.md#cap-changes-per-caller) |
| `CRN-JOB-NOT-EXPOSED` | An MCP or API caller tried to schedule a job type not listed in `s.ExposeJobs`, or to change the payload of a job of such a type (`update_job`, `PATCH /v1/jobs/{id}`); HTTP 403 | [MCP server](mcp.md#exposed-job-types) |
| `CRN-APPROVAL-INVALID` | A call carries an `approvalRequestId` that is not approved, already used, created by another caller or on the other endpoint, or for another operation or other arguments; nothing changes; HTTP 409 | [MCP server](mcp.md#human-approval) |
| `CRN-NOT-FOUND` | A call names a job, recurring job, queue or approval request that does not exist: pause, resume, trigger, preview or backfill of an unknown recurring job, or an MCP or API call; HTTP 404 | [Scheduling](scheduling.md#pause-resume-trigger), [HTTP API](api.md#errors) |
| `CRN-JOB-STATE` | An MCP or API call asks for something the job's state does not allow (retry a running job, update a started one); nothing changes; HTTP 409. In code, the method returns `false` | [HTTP API](api.md#errors) |
| `CRN-INVALID-REQUEST` | Input fails validation: an MCP or API argument (a payload that does not match the job type, an argument or member the call does not declare; an invalid schedule is `CRN-SCHED-INVALID`), an empty bulk filter, a page size outside 1 to 500, `Debounce` without an idempotency key, `AddToDbContextAsync` with an idempotency key or a tenant, or with a storage that is not EF Core, a poll item with an empty key (the `<job>:poll` execution is dead-lettered), a `RunOnFiles` folder that does not exist (at the node's start) or cannot be written to (the `<job>:poll` execution is dead-lettered); the error lists each problem; HTTP 400 | [HTTP API](api.md#errors) |
| `CRN-APPROVAL-REQUIRED` | The [remote client](api.md#remote-client) made a call the server holds for approval; the exception carries `ApprovalRequestId`; nothing changes | [HTTP API](api.md#remote-client) |
| `CRN-WORKFLOW-VERSION-MISSING` | A durable workflow run resumes but the version it started with is no longer registered; its job is dead-lettered without retries and the run is `Failed` | [Chaining and workflows](workflows.md#change-a-workflows-code-versions) |
| `CRN-ALERT-FAILED` | A test alert (`AlertService.SendTestAsync`, the dashboard's **Send test alert**) was refused by its channel or got no answer within 10 seconds; the error names the channel and the HTTP status, never the webhook URL | [Alerts](alerts.md#send-a-test-alert) |
| `CRN-SCRIPT-NOT-FOUND` | A [Python job](python-jobs.md)'s or [Node.js job](node-jobs.md)'s script does not exist at startup (the host does not start; the error names the full path), or uv, the interpreter or `node` cannot be started (the attempt fails and is retried; the error names the command and says to install uv or set `python.Interpreter`, or to install Node.js or set `node.NodePath`) | [Python jobs](python-jobs.md#uv-or-an-interpreter), [Node.js jobs](node-jobs.md#the-command) |
| `CRN-SCRIPT-EXIT` | A [Python job](python-jobs.md)'s or [Node.js job](node-jobs.md)'s script exited with a code other than 0; the error gives the exit code and the last 20 lines of standard error; the retry policy applies | [Python jobs](python-jobs.md#the-scripts-contract) |
| `CRN-DELIVERY-REFUSED` | A [result delivery](integrations.md#what-the-target-answers) got an answer retrying cannot fix: a `3xx` or `4xx` other than `408` and `429`, or a followed redirect that turned the POST into a `GET`; the `<job>:send` job is dead-lettered without retries; the error names the HTTP status (or the redirect) and the client | [Integrations](integrations.md#what-the-target-answers) |
| `CRN-WEBHOOK-SIGNATURE` | A [webhook](integrations.md#answers) request failed its verifier: a missing or wrong signature, a Standard Webhooks timestamp more than 5 minutes away, a missing or unknown API key, or a `Verify` rule that returned `false`; nothing is enqueued; the error never shows the expected signature or the secret; HTTP 401 | [Integrations](integrations.md#verify-the-sender) |
| `CRN-WEBHOOK-TOO-LARGE` | A [webhook](integrations.md#answers) body is over `hook.MaxBodySize` (1 MiB by default); Cronlyn stops reading at the limit; nothing is enqueued; HTTP 413 | [Integrations](integrations.md#answers) |
| `CRN-APPROVAL-FORBIDDEN` | A user without `approvals:decide`, refused by an `Authorize` rule, or who created the request (four-eyes) tried to approve it, or one of the first two tried to reject it; the request stays pending; audited | [Security](security.md#four-eyes-approvals) |

## Analyzers

The analyzers ship inside the `Cronlyn` package.

| Id | Severity | Reports | Code fix |
| --- | --- | --- | --- |
| `CRN001` | Error | Two jobs with the same name, for example `Duplicate job name 'send-welcome-email'` | |
| `CRN002` | Error | Two `[CronlynJob]` classes whose generated registration methods would clash: the same class name in different namespaces, or `Pipeline` and `PipelineJob` (a trailing `Job` is counted once, so both give `AddPipelineJob`), for example `Job classes Billing.SendWelcomeEmail and Marketing.SendWelcomeEmail would generate the same method AddSendWelcomeEmailJob: give them different class names` | |
| `CRN010` | Error | An invalid cron expression in `RunOn` or in the `Cron` of a `RecurringSchedule`, `H` forms and `L`, `W`, `#` included, for example `Invalid cron expression, hour must be 0-23` | |
| `CRN020` | Warning | An async call in a job that does not pass the `CancellationToken` although the method accepts one | Adds the token to the call |
| `CRN030` | Error | A payload type that is not JSON-serializable, for example a `Stream` property | |
| `CRN031` | Error | A payload passed to `EnqueueAsync<TJob>`, `ScheduleAsync<TJob>`, `AddOrUpdateRecurringAsync<TJob>` or `JobRequest.Create<TJob>` that does not match the job's payload type | |

## Cron validation

| Member | Behavior |
| --- | --- |
| `CronlynCron.TryParse(cron, timeZone, out error)` | Validates a cron expression and an IANA time zone with no host; never throws. See [Validate and preview a cron expression](scheduling.md#validate-and-preview-a-cron-expression) |
| `CronlynCron.GetNextOccurrences(cron, timeZone, after, count, recurringJobName)` | The next 1 to 100 occurrences strictly after `after`, in the schedule's local offset, without calendars; `recurringJobName` is required for an `H` expression |

## Current node

| Member | Behavior |
| --- | --- |
| `ICronlynNode.NodeId` | The `Node.Name` the node writes to storage |
| `ICronlynNode.IsRunning` | `true` from the end of the host's start until the node begins to stop |
| `ICronlynNode.StopAsync(cancellationToken)` | Stops this node alone, idempotent; there is no restart. Registered by `AddCronlyn`, not by `AddCronlynClient`. See [The current node](storage-and-clustering.md#the-current-node) |

## Telemetry names

| Kind | Name |
| --- | --- |
| `ActivitySource` | `Cronlyn` |
| `Meter` | `Cronlyn` |
| Metrics | `cronlyn.jobs.executed`, `cronlyn.jobs.failed`, `cronlyn.jobs.duration`, `cronlyn.jobs.start_delay`, `cronlyn.jobs.running`, `cronlyn.jobs.misfired`, `cronlyn.queue.depth`, `cronlyn.queue.oldest_due_age`, `cronlyn.storage.duration`, `cronlyn.alerts.sent`, `cronlyn.alerts.failed` |
| Metric tags | `cronlyn.job.name`, `cronlyn.queue.name`, `cronlyn.storage.operation`, `cronlyn.alert.channel`, `error.type` |
| Execution span | Named after the job, kind `Consumer`, one per attempt; tags `cronlyn.job.name`, `cronlyn.queue.name`, `cronlyn.job.id`, `cronlyn.job.attempt` and `cronlyn.job.outcome` (`Succeeded`, `Failed`, `TimedOut`, `Cancelled`, `Skipped`, `Released` or `Throttled`) |
| Storage spans | `cronlyn.storage.<operation>`, only under a current span |
| Log scope properties | `JobId`, `JobName`, `Attempt` |
| Script span attribute | `cronlyn.script.exit_code` ([Python jobs](python-jobs.md), [Node.js jobs](node-jobs.md)) |
| Health checks | `cronlyn-storage`; `cronlyn-job:<name>` for each job with `RequireSuccessWithin` or `RequireSuccessBy` |
| Health check tag | `cronlyn` |
| LLM span | `chat {model}`, kind `Client`, one per model call; tags `gen_ai.operation.name` (`chat`) and, when a job makes the call, `cronlyn.job.id` |
| LLM span attributes | `gen_ai.request.model`, `gen_ai.response.model`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`; with `RecordContent`, `gen_ai.input.messages` and `gen_ai.output.messages` |
| LLM attempt metadata | `llm.alias`, `llm.model`, `llm.input_tokens`, `llm.output_tokens`, `llm.cost`, `llm.currency` (models with a price), `llm.fallback` |
| Calendar metadata | `cronlyn.skip_reason` (a `Skipped` execution: holiday, calendar rule, overlap), `cronlyn.postponed_from` (UTC, ISO 8601) and `cronlyn.postpone_reason` (a postponed execution) |
| Throttled attempt metadata | `cronlyn.throttled`: `rate-limit` ([rate limit](execution.md#rate-limits)), `cost-limit`, `tokens-per-minute`, `provider-rate-limit` or `batch` (LLM jobs) |
| Skipped execution metadata | `cronlyn.skip_reason`: a holiday, or `vetoed: <message>` for an occurrence an [enqueue filter](execution.md#enqueue-filters) refused |
| Run report (attempt metadata) | `cronlyn.summary`, `cronlyn.metric.<name>`; read them as `JobAttempt.Summary` and `JobAttempt.Metrics` |
| Failed attempt metadata | `cronlyn.event`: `DeadLettered` or `RetryScheduled`, and `cronlyn.next_attempt_at` (UTC, ISO 8601) for a retry: the [event](api.md#event-stream) the attempt's end made, kept when the job is retried by hand |
| Job event kinds | `Started`, `Succeeded`, `RetryScheduled`, `DeadLettered`, `Cancelled`, `Skipped`, `Expired` |
| Health item kinds that alert | `Failing`, `Slow`, `MissedDeadline`, `NoRecentSuccess`; also the first items of `IJobScheduler.GetHealthAsync`, `get_health` and `GET /v1/health`, one per job (one per execution for `Slow`) |
| Log events | `FollowUpJobsDropped` (error), `ExecutionLogsDropped` (error), `CostLimitReached` (warning), `LlmUsageNotRecorded` (warning), `JobEventHandlerFailed` (warning), `RetryPolicyProviderFailed` (warning, the job's own retry policy applies), `JobEventsDropped` (warning, at most once a minute), `AlertNotSent` (warning), `AlertDropped` (error), `AlertCheckFailed` (warning), `ThroughputCountsDropped` (warning, at most once a minute), `FileNotMoved` (warning), `JobChangeReadFailed` (warning, the API's event stream; retried a second later); [Python](python-jobs.md) and [Node.js](node-jobs.md) jobs: `ScriptStarting` (information), `ScriptOutput` (information, one per standard output line), `ScriptError` (warning, one per standard error line), `ScriptReportInvalid` (warning), `ScriptMetricRefused` (warning) |
| Throughput counters | `cronlyn:throughput:m:{yyyyMMddHHmm}:{State}`, `cronlyn:throughput:h:{yyyyMMddHH}:{State}`, `cronlyn:throughput:d:{yyyyMMdd}:{State}`; UTC, `{State}` a final state or `Running` (minute only); read with `IJobScheduler.GetThroughputAsync` |

## Defaults

`new JobBuilder()` and `new JobBuilder<TPayload>()` are public so a test can apply a job's configuring delegate ([Test a job's options](testing.md#test-a-jobs-options)); a builder made that way has these defaults.

| Setting | Default |
| --- | --- |
| EF Core table schema (`ApplyCronlynConfiguration`) | `cronlyn` (prefix `cronlyn_` on SQLite and MySQL); `ApplyCronlynConfiguration("ops")` replaces it, and a name that is not an identifier throws `ArgumentException` |
| Retry policy | 5 attempts, exponential from 2 seconds, ±20% jitter, every exception retried |
| Retry policy provider (`AddRetryPolicyProvider`) | None: `job.Retry` decides every retry |
| Timeout | None |
| Time-to-live | None |
| Misfire policy | `RunOnce` |
| Misfire threshold (`cronlyn.MisfireThreshold`) | An occurrence more than 1 minute late is misfired |
| Workers per node (`cronlyn.Node.Workers`) | 5 per processor, at most 20 |
| Node polling and heartbeat interval | 1 second |
| Overlap policy (`job.Overlap`) | `Skip`, per recurring job; with `BufferOne` and `CancelPrevious`, one `Running` execution per recurring job, enforced by the storage |
| Recurring job name | The job name for the schedule declared with `RunOn`; `^[A-Za-z0-9][A-Za-z0-9._:@-]{0,199}$`, unique across jobs |
| Fixed interval (`RecurringSchedule.Interval`) | At least 1 second; slots from `StartAt`, else from the registration (first occurrence one interval later); whole days keep the local time |
| Start, end, maximum | None; `StartAt` and `EndAt` both included |
| `H` in cron | FNV-1a (32 bits) of `{recurringJobName}/{field position}`; 1 to 28 in day of month |
| Recurring jobs page (`QueryRecurringJobsAsync`) | 50 (`limit`), ordered by name |
| Occurrence preview (`POST /v1/recurring-jobs/{name}/preview`) | 5 occurrences (`count`), at most 100 |
| Recurring jobs from configuration (`AddRecurringJobs`) | None; read at startup, each entry `Enabled` by default; a missing section removes nothing |
| Backfill (`BackfillAsync`, `backfill_job`) | Both ends included, in the past, at most 1000 occurrences, deduplicated by occurrence key |
| Batch enqueue (`EnqueueManyAsync`, `POST /v1/jobs/batch`, operation id `schedule_jobs`) | 1 to 1000 jobs, stored in one transaction, all or none; an error names the job's index (`jobs[2]:`); over the API, one change toward `MaxChangesPerMinute` and one audit entry `schedule_jobs` |
| Calendars (`SkipOn`, `PostponeOn`) | None; in the calendar's time zone, else the recurring job's, else UTC; a skipped execution is `Skipped` with `cronlyn.skip_reason`; postponing looks at most 366 days ahead; retries are postponed out of blocked times; holiday providers are asked once per (calendar, year) per scheduler cycle |
| Rate limit (`job.RateLimit`) | None; fixed windows aligned on the UTC clock, one counter per rate-limit key (`*` without a key) |
| Queue | `default` |
| Paused queues | None; every node reads them at each poll (`PauseQueueAsync`, audit actions `pause-queue` and `resume-queue`) |
| Pause reason (queues and recurring jobs) | Optional, at most 500 characters, cleared on resume |
| Queues per node (`cronlyn.Node.Queues`) | Every queue the node knows; a list filters them, priority stays that of `cronlyn.Queues` |
| Waiting for a job (`WaitForCompletionAsync`) | Reads the storage every second; returns the job as it is when the timeout elapses |
| Bulk calls (`RetryManyAsync`, `CancelManyAsync`, `DeleteManyAsync`, `retry_jobs`, `cancel_jobs`, the API's bulk routes) | Refuse a filter without any criterion; oldest first, jobs created after the first call left out; MCP and API: 50 jobs per call, with a cursor |
| `QueryJobsAsync` and API pages | 50 jobs, at most 500, newest first |
| Tenant claims | Round-robin between the tenants of a queue once it held a job with a tenant; jobs without a tenant share one turn |
| Cron time zone | UTC |
| Tags | None; at most 20 a job, keys of 1 to 64 letters, digits, `.`, `_`, `-` (`cronlyn.` reserved: Cronlyn sets `cronlyn.source-job` on a result delivery, which does not count toward the 20), values of 1 to 200 characters, no control characters; a tag the secret redactor would hide is refused; every violation is `CRN-INVALID-REQUEST`; set at enqueue only; inherited by continuations and compensations; filter with `JobFilter.Tags`, `tags` in MCP arguments and API bodies, `tag=key:value` (repeatable) in API query strings |
| Run report | None; summary redacted then cut to 1000 characters when saved, at most 20 metrics an attempt |
| Job events | In process, after the storage recorded the change, at most once; up to 10,000 waiting events, then dropped |
| Alerts | None until a channel is registered; `job.FailingAfter` 1 (the first dead letter), no `SlowAfter`, `AlertChannels` = `alerts.DefaultChannels` (none) |
| Alert checks | `Failing` after each recorded dead letter or success, `Slow` by a timer on the running node, the deadline rules every 15 seconds on every node; one message per incident and channel across nodes |
| Alert posts | 10-second timeout; no redirects; a refused post retried by the sending node every 2 minutes for 1 hour; HTTPS only (`http://` for loopback only) |
| Result delivery (`job.SendResultTo`) | A `<job>:send` job with the job's retry policy, queue, tags, tenant and alert channels; a 30-second timeout unless the job sets `Timeout`; retry attempts and delays of the job, without its `DoNotRetry` exceptions; `Retry-After` honoured up to 1 hour; redirects as the named client handles them, but one that turns the POST into a `GET` is refused; the client's `HttpClient.Timeout` does not apply; a relative path without a leading `/`; HTTPS only (`http://` for loopback only) |
| Poll triggers (`job.RunOnPoll`) | A `<job>:poll` recurring job and job; interval at least 1 second (else `CRN-INVALID-REQUEST` at startup); no retries; the job's queue; the cursor in the key/value store, scope `cronlyn-poll`, key the job's name, saved once every item is enqueued; each item's key is the idempotency key; items enqueued in batches of 500; run report `<n> items, <m> new jobs` |
| File triggers (`job.RunOnFiles`) | A poll (`<job>:poll`) every 30 seconds (`Every`); pattern `*`; top-level files only, names starting with `.` ignored; a file is taken when its length and last write time are unchanged on two scans in a row; claimed by an atomic rename into `<folder>/.cronlyn/work/<id>-<name>`; the job's idempotency key and tag `cronlyn.file` are the claim's id; a claimed file that never got a job is enqueued at the next scan, one whose job is deleted (by hand or by retention) never runs again; after success moved to `<folder>/done` (`AfterFile.Move`, a unique name when taken) or deleted (`AfterFile.Delete`); a missing folder fails the node's start, a folder that cannot be written to dead-letters the poll, both with `CRN-INVALID-REQUEST` |
| Webhook triggers (`job.RunOnWebhook`, `app.MapCronlynWebhooks()`) | Mapped at `/cronlyn/hooks/{name}`; exactly one verifier per webhook; bodies up to 1 MiB (`hook.MaxBodySize`); Standard Webhooks timestamps within 5 minutes of now; the delivery id (`webhook-id`, or `hook.DeliveryIdHeader`) is the idempotency key; audited with the source `webhook` |
| Success deadline (`RequireSuccessBy(deadlineCron, timeZone, grace)`) | UTC, no grace; the first deadline judged is the first after the job was registered |
| Throughput counters | Written by each node at its next cycle (every second); minute counters kept 2 hours, hour counters 2 days, day counters 8 days (then collected by the daily cleanup); a bucket that ended more than 1 minute ago is kept in memory by the reading process |
| Queue gauges | Read from the storage every 15 seconds, per job name and actual queue |
| Idempotency window | 24 hours |
| Redis keys | Prefixed `{cronlyn}:`, one hash slot of a Redis Cluster; every Lua script declares the prefix as its key; `{cronlyn}:changes` is the event stream's index (members `<job id>:<attempt>:s`, `<job id>:<attempt>:e`, `<job id>:f`, scored by the change time in milliseconds since 0001-01-01 UTC) |
| Finished execution retention | 30 days, every final state except `DeadLettered` |
| Retention of a job type (`job.Retention`) | None: the finished execution retention; at least more than zero, or startup fails with `<job>: Retention must be more than zero`; reported as `retention` by `list_job_types` and `GET /v1/job-types` |
| Dead node delay | More than 60 seconds without a change of its heartbeat, measured on the clock of the node that checks, every second |
| Lost-claim check | Every half `NodeTimeout` (30 seconds), and on a graceful stop: a node releases the jobs `Running` under its name that it is not running |
| Heartbeat during a long cycle | Every quarter `NodeTimeout` (15 seconds), from a timer outside the cycle |
| Recording an outcome while the storage is down | Retried after 1, 2, 4, 8, 16 seconds, then every 30 seconds, until the storage answers; refused 3 times while the storage answers reads, it is recorded without the log lines not stored yet (`ExecutionLogsDropped`) or without its follow-up jobs (`FollowUpJobsDropped`) |
| Shutdown grace period | The host's `HostOptions.ShutdownTimeout` |
| Dashboard path | `/cronlyn`, local requests only until `cronlyn.AddSecurity` is configured |
| Aspire dashboard link (`WithCronlynDashboard`) | `/cronlyn` on each HTTP and HTTPS endpoint of the resource, named "Cronlyn dashboard" |
| Dashboard refresh | Every second: an open page reads the storage again |
| MCP endpoint | `/cronlyn/mcp`, authentication required, read-only (`jobs:read`) until `cronlyn.AddSecurity` is configured |
| Permissions with `cronlyn.AddSecurity` | Only those of the rules a user matches; none implied |
| Payloads in the dashboard and `get_job` (`s.PayloadPermission`) | Shown to users with `jobs:write`, secrets redacted; `[REDACTED]` for everyone else |
| Secrets in the dashboard | Redacted for every user (logs, attempt errors, audit page) |
| Secrets in exceptions on spans and in Cronlyn's logs | Redacted (`exception.message`, `exception.stacktrace`, the span status, the logged exception) |
| HTTP API | `/cronlyn/api`, routes under `/v1`, authentication required, read-only (`jobs:read`) until `cronlyn.AddSecurity` is configured; changes need `Content-Type: application/json` |
| Exposed job types (`s.ExposeJobs`) | None: MCP and API callers schedule nothing until job types are listed |
| Approvals (`s.RequireApproval`) | None; by action, for MCP and API callers only |
| Changes per caller (`s.MaxChangesPerMinute`) | No cap; with one, per authenticated caller and UTC minute, MCP and API together, dry runs not counted |
| MCP page size | 50 items (every list and bulk tool) |
| Waiting for a job over MCP and the API (`waitSeconds`, `?wait=`) | At most 60 seconds |
| Event stream (`GET /v1/events`, operation id `stream_events`) | `jobs:read`; from now, or after `Last-Event-ID` or `?after=`; one storage read a second per node shared by every stream, 1000 changes a read, each read starting 5 seconds before the previous one; a `: ping` comment every 15 seconds; a stream more than 10,000 changes behind is closed; in-memory, EF Core and Redis storage |
| Dashboard page size | 50 items (runs, dead letters, audit log, each page of a bulk retry or cancel) |
| Dashboard counts | As is below 1 000, then in metric form with one decimal (`490.2k`, any server culture), the exact value on hover |
| Dashboard toast | 6 seconds on screen |
| Dashboard job page | The last 48 executions (tiles and bars), the 10 newest in Recent runs, the next 12 occurrences, the first 100 recurring jobs of a job type; Run now audited as `run-now` |
| Dashboard overview | 6 Needs attention rows, 6 next runs, the factory floor in the Queues panel (12 queues listed on a phone); Throughput over the last 60 minutes per minute (`range=1h`), the last 24 hours or 7 days read at most once a minute |
| Dashboard factory floor | At `/cronlyn/floor`; 5 belts, 4 machines and 3 pallets on the Overview and the Queues page, 12, 12 and 9 on the floor page; more than 3 machines share one label |
| Factory floor pallets | One per error code (else the short exception type of the last attempt, else `Unknown`), grouped from the newest 1 000 dead letters; 50 per pallet, 3 wrapped pallets high at most |
| Factory floor crates | One per execution dead-lettered since the last read, to its pallet, at most 2 per belt per second; successes flow at the last minute's rate, 0.4 to 3 crates a second while anything shipped, none when nothing did; none on the first read, under `prefers-reduced-motion`, while the tab is hidden or while the connection is down |
| Factory floor drawing | three.js 0.160.0 and OrbitControls (MIT), vendored in `Cronlyn.Dashboard` (`wwwroot/vendor/three/`, about 702 KB) and loaded only when a scene is on screen; a 2D SVG plan without WebGL |
| Dashboard command palette | ⌘K or Ctrl+K; 8 results at most, pages first |
| Dashboard theme | Follows the system's light or dark setting; the toggle in the top bar overrides it, stored in the browser (`localStorage`, key `cronlyn-theme`) |
| Dashboard in the host's theme (`MapCronlynDashboard(o => ...)`) | Off. `o.ThemeStorageKey` names the host's `localStorage` key: no toggle, `cronlyn-theme` ignored, a name not in `o.ThemeMap` (`light` and `dark` by default) follows the system setting |
| Dashboard's extra stylesheets (`o.Stylesheets`) | None; linked after the dashboard's own, in order |
| Approver role without `cronlyn.AddSecurity` | `CronlynApprover` |
| API key scheme | `CronlynApiKey`; keys in `Authorization: Bearer` or `X-Api-Key`, accepted by the MCP endpoint and the HTTP API; audit actor `api-key:<name>` |
| Audit sources | `code`, `dashboard`, `mcp`, `api`, `webhook` |
| OIDC preset cookie | `cronlyn.<scheme>`, HTTP-only, `SameSite=Lax`, 8 hours, sliding |
| Local dashboard next to API keys (`s.KeepLocalDashboard`) | `false`; `true` keeps the local-only dashboard with every job action and the audit log when `AddSecurity` is configured; with `AddOidc`, startup fails with `KeepLocalDashboard cannot be combined with a dashboard sign-in` |
| Open dashboard revalidation (`s.DashboardRevalidationInterval`) | The sign-in cookie's expiry on every action; `RevalidateDashboardUser` checks every 1 minute |
| Approving your own approval request | Refused (four-eyes), whatever your permissions |
| Approval timeout | None: a request without a timeout never expires |
| Fan-in policy | `AllMustSucceed` |
| Fan-out branches | Stored in one atomic batch: all or none |
| Fan-out branch key and tags | `cronlyn-fan-out:<id>:<index>` and the reserved tag `cronlyn.fan-out` (the fan-out id); `FanOutBranchOptions` sets the key and adds tags |
| Fan-in check | At most one per fan-out and second after branch executions (key `cronlyn-fan-out:<id>:check:<second>`, run at the start of the second after next), and once a minute while the fan-out runs; it counts the branches by tag and state and reads no branch |
| Fan-in outputs | `FanInOutputs.Results` (the array of outputs); `FanInOutputs.Counts` gives the merge job a `FanOutCounts` |
| Fan-out branch page (`GetBranchesAsync`) | 1 000 branches, at most 1 000, in the order of the payloads |
| Workflow version | 1 (`AddWorkflow` without a version); a run resumes only with the version it started with |
| Published workflow events kept | The finished-execution retention, 30 days |
| Structured-output retries | 2 |
| Throttling limit for HTTP 429 | 1 hour in total |
| Daily cost limit overshoot | At most one call's estimated cost (prompt characters / 4 in, `MaxOutputTokens` out), reserved before each call |
| Shortest wait after HTTP 429 | 1 second (`Retry-After: 0` or a past date counts as 1 second) |
| Model fallback | After 3 consecutive attempts with the provider unavailable (HTTP 429 and invalid output excluded) |
| LLM prompt and response in traces | Off |
| LLM spend per UTC day | Recorded for models with a price, kept 32 days; the dashboard's LLM usage page shows the last 7 days |
| LLM usage per job and model | Calls, input and output tokens and estimated cost per UTC day for every LLM call (cost for models with a price), kept 2 days; the dashboard's LLM usage page shows today |
| Python jobs (`cronlyn.AddPython`) | `uv run --script <full path>` (`UvPath` `"uv"`, looked up on `PATH`); with `Interpreter`, `<Interpreter> <full path>`; working directory `ContentRootPath`; log lines cut at 4,000 characters; the last 20 lines of standard error in a `CRN-SCRIPT-EXIT` error |
| Stopping a Python job (`StopGracePeriod`) | 10 seconds between `SIGTERM` and killing the process tree (Windows: killed at once); the children of a script that has exited are left running |
| Node.js jobs (`cronlyn.AddNodeJs`) | `<NodePath> <full path>` (`NodePath` `"node"`, looked up on `PATH`), no other argument or flag; working directory `ContentRootPath`; packages from the `node_modules` next to the script or above it, never installed by Cronlyn |
| Stopping a Node.js job (`StopGracePeriod`) | 10 seconds between `SIGTERM` and killing the process tree (Windows: killed at once); the children of a script that has exited are left running |
| LLM job mode | `Realtime`; with `Batch`, a batch window of 10 minutes |

## Configuration keys

| Key | Content |
| --- | --- |
| `<section>:<name>:Hash` | An API key's SHA-256, 64 hex digits (`CronlynApiKeys.Hash`); the section is the one given to `s.AddApiKeys`, for example `Cronlyn:ApiKeys` |
| `<section>:<name>:Job` and the properties of `RecurringSchedule` (`Cron`, `Interval`, `AfterCompletion`, `TimeZone`, `StartAt`, `EndAt`, `MaxOccurrences`, `SkipOn`, `PostponeOn`), `Payload` (a JSON string), `Enabled` | A recurring job read by `cronlyn.AddRecurringJobs(section)`, for example `Cronlyn:RecurringJobs`; see [Recurring jobs from configuration](scheduling.md#recurring-jobs-from-configuration) |
| `<section>:<name>:Permissions` | Its permissions: an array, or one comma- or space-separated string of `jobs:read`, `jobs:write`, `jobs:delete`, `approvals:decide`, `audit:read` |

## Documentation for coding assistants

Cronlyn gives coding assistants what they need to use it correctly the first time:

- **[`llms.txt`](llms.txt)**: an index of every documentation page with a one-line description, in the [llmstxt.org](https://llmstxt.org) format. It lives in the `docs` folder next to the pages, and the specs check that it lists every page.
- **[`llms-full.txt`](https://atypical-consulting.github.io/Cronlyn/llms-full.txt) on the website**: every page in one file, in the order of the documentation menu, built from these pages with the site.
- **`AGENTS.md` at the root of the `Cronlyn` NuGet package**: the main patterns and anti-patterns, available offline wherever the package is installed.
- **These pages inside the `Cronlyn` NuGet package**: every page and `llms.txt` under `docs/`, at the version you reference, for example `~/.nuget/packages/cronlyn/<version>/docs/llms.txt`. An assistant reads the index, then opens or searches only the page it needs, offline.
- **Compiled samples**: the specs compile every C# code block in this documentation, the website tutorial, the repository README and the package READMEs shown on nuget.org against the current source.

## Project and item templates

```bash
dotnet new install Cronlyn.Templates
dotnet new cronlyn-worker -n Acme.Jobs
```

`Cronlyn.Templates` holds three templates. Each one references the Cronlyn packages at the version of the template package you installed.

### `cronlyn-worker`

Creates an ASP.NET Core worker with a sample recurring job (`heartbeat`, every minute), SQLite storage, the dashboard and the MCP server, then restores its packages. Its `CLAUDE.md` points coding assistants to the documentation inside the `Cronlyn` package at the referenced version. After `dotnet run`, the dashboard answers local requests at `/cronlyn`, and the MCP endpoint at `/cronlyn/mcp` answers 401 until your app issues tokens to its callers ([MCP server](mcp.md#authentication)). The launch profile runs the app in the `Development` environment, where ASP.NET Core serves the static web assets the dashboard needs (its stylesheet and Blazor's script) from the build output; in other environments they are served from the published output (`dotnet publish`).

| Option | Default | Effect |
| --- | --- | --- |
| `-f\|--framework net11.0\|net10.0` | `net11.0` | The target framework. `net10.0` (the LTS release) also picks the EF Core 10 provider packages |
| `--storage sqlite\|postgres\|sqlserver\|mysql\|redis\|inmemory` | `sqlite` | The [storage provider](storage-and-clustering.md#storage-providers). The EF Core choices add an `AppDbContext` and create the Cronlyn tables at startup with `EnsureCreated`; `inmemory` loses its jobs on restart |
| `--no-dashboard` | off | Leaves out `Cronlyn.Dashboard`: nothing is mapped at `/cronlyn` |
| `--no-mcp` | off | Leaves out `Cronlyn.Mcp` and the bearer-token scheme: nothing is mapped at `/cronlyn/mcp` |
| `--ai` | off | Adds `Cronlyn.AI` and a sample [LLM job](llm-jobs.md), `summarize-text`, with a token budget of 2000, on an OpenAI-compatible endpoint read from the `Llm` section of `appsettings.json` |
| `--no-restore` | off | Does not restore the packages after creating the project |
| `--CronlynVersion <version>` | the template package's version | The version of the Cronlyn packages to reference |

The connection string `cronlyn` in `appsettings.json` points at a server on `localhost` with development credentials; replace them with yours:

| Storage | Connection string |
| --- | --- |
| `sqlite` | `Data Source=cronlyn.db` |
| `postgres` | `Host=localhost;Port=5432;Database=cronlyn;Username=postgres;Password=postgres` |
| `sqlserver` | `Server=localhost,1433;Database=cronlyn;User Id=sa;Password=Your_password123;TrustServerCertificate=True` |
| `mysql` | `Server=localhost;Port=3306;Database=cronlyn;User=root;Password=root` |
| `redis` | `localhost:6379` |
| `inmemory` | none |

With `--ai`, the `Llm` section sets `Endpoint` (`http://localhost:1234/v1`, LM Studio; Ollama is `http://localhost:11434/v1`) and `Model`. The template commits no key: local servers ignore it, and for a hosted provider you set `Llm:ApiKey` in an environment variable (`Llm__ApiKey`) or with `dotnet user-secrets`. The sample job is enqueued, never scheduled, so the app starts without an LLM.

### `cronlyn-job`

```bash
dotnet new cronlyn-job -n SendReport
```

Creates `SendReport.cs` in the current folder: a `SendReportPayload` record and a `SendReport` class with `[CronlynJob("send-report")]` that implements `IJob<SendReportPayload>` and passes its `CancellationToken` on. The namespace is the project's root namespace. Register the job with `cronlyn.AddSendReportJob()`.

### `cronlyn-llm-job`

```bash
dotnet new cronlyn-llm-job -n ClassifyReview
```

Creates `ClassifyReview.cs`: an input record, an output record for the structured output, and a `ClassifyReview` class with `[CronlynJob("classify-review")]` that derives from `LlmJob<ClassifyReviewInput, ClassifyReviewOutput>`, with a `TokenBudget` constant of 2000. The project needs `Cronlyn.AI` (`cronlyn-worker --ai`). Register the job with `cronlyn.AddClassifyReviewJob(job => job.TokenBudget = ClassifyReview.TokenBudget)`.
