# Guides by task

The other pages are organised by feature. This one starts from what you want to do and points to the section that shows how.

## Schedule

| I want to | Read |
| --- | --- |
| Run a job every night at 2:00, Paris time, through daylight saving changes | [Time zones and daylight saving time](scheduling.md#time-zones-and-daylight-saving-time) |
| Run a job once, an hour from now | [Run later](scheduling.md#run-later) |
| Run a job every 10 minutes, counted from the end of the previous run | [Fixed intervals](scheduling.md#fixed-intervals) |
| Give one job type several schedules, each with its own payload | [Recurring jobs and their names](scheduling.md#recurring-jobs-and-their-names) |
| Stop a schedule after a date or a number of runs | [Start, end and a maximum number of occurrences](scheduling.md#start-end-and-a-maximum-number-of-occurrences) |
| Skip weekends and public holidays | [Holidays and calendars](scheduling.md#holidays-and-calendars) |
| Catch up on the runs missed while the app was down | [Misfires](scheduling.md#misfires) and [Backfill a past range](scheduling.md#backfill-a-past-range) |
| Keep a slow run from overlapping the next one | [Overlapping runs](scheduling.md#overlapping-runs) |
| Change or pause a schedule without redeploying | [Manage recurring jobs at runtime](scheduling.md#manage-recurring-jobs-at-runtime) |
| Read schedules from `appsettings.json` | [Recurring jobs from configuration](scheduling.md#recurring-jobs-from-configuration) |
| Run a Python script with pandas every weekday evening | [Python jobs](python-jobs.md#register-a-python-job) |
| Run a Node.js script that calls a SaaS API through its npm SDK every 15 minutes | [Node.js jobs](node-jobs.md#register-a-nodejs-job) |

## Make jobs reliable

| I want to | Read |
| --- | --- |
| Run a recurring job once per occurrence, whatever the number of nodes | [One execution per cron occurrence](execution.md#one-execution-per-cron-occurrence) |
| Never enqueue the same order twice | [Idempotency keys](execution.md#idempotency-keys) |
| Retry with backoff, but not on an exception that cannot succeed | [Retries](execution.md#retries) |
| Replay every job that failed during an outage | [Replay dead-lettered jobs in bulk](execution.md#replay-dead-lettered-jobs-in-bulk) |
| Stop a job that hangs | [Timeouts](execution.md#timeouts) and [Cancellation](execution.md#cancellation) |
| Run at most three exports at a time | [Concurrency limits](execution.md#concurrency-limits) |
| Call a partner API at most 100 times a minute | [Rate limits](execution.md#rate-limits) |
| Enqueue a job only if my order is saved | [Enqueue with SaveChanges](storage-and-clustering.md#enqueue-with-savechanges), or [in the same transaction as your data](storage-and-clustering.md#enqueue-in-the-same-transaction-as-your-data) |
| Drop a job that is useless when late, such as a one-time password | [Time-to-live](execution.md#time-to-live) |
| Let running jobs finish when the app stops | [Graceful shutdown](execution.md#graceful-shutdown) |

## Chain jobs

| I want to | Read |
| --- | --- |
| Run a job after another one succeeds | [Continuations](workflows.md#continuations) |
| Undo the earlier steps when a later one fails | [Compensation](workflows.md#compensation) |
| Split a large import into batches, then merge the results | [Fan-out and fan-in](workflows.md#fan-out-and-fan-in) |
| Wait for a person's approval in the middle of a process | [Wait for human approval](workflows.md#wait-for-human-approval) |

## Run in production

| I want to | Read |
| --- | --- |
| Check my settings before going live | [Production checklist](production.md) |
| Run several nodes against one database | [Multi-node](storage-and-clustering.md#multi-node) |
| Keep heavy jobs off the web servers | [Node roles](storage-and-clustering.md#node-roles) |
| Enqueue from an app that never runs jobs | [Client mode](storage-and-clustering.md#client-mode) |
| Find out why a job did not run | [Why didn't a job run?](execution.md#why-didnt-a-job-run) and [Troubleshooting](troubleshooting.md) |
| Get a Slack or Teams message when a nightly job fails | [Alerts](alerts.md) |
| Know when a recurring job has not succeeded in time | [Per-job health](observability.md#per-job-health) and [A deadline](alerts.md#a-deadline) |
| Let the support team retry jobs but not delete them | [Permissions](security.md#permissions) |
| Test a monthly job without waiting a month | [Testing](testing.md) |
| Upgrade to a new version | [Upgrading](upgrading.md) |

## AI agents and other services

| I want to | Read |
| --- | --- |
| Call an LLM from a job, within a daily budget | [Daily cost limit](llm-jobs.md#daily-cost-limit) |
| Let an AI agent schedule jobs, with a person approving deletions | [Human approval](mcp.md#human-approval) |
| Start and follow jobs from another service over HTTP | [Routes](api.md#routes) and [Remote client](api.md#remote-client) |
| Run a job when Shopify, GitHub, Stripe or another system sends a webhook, once per delivery | [Trigger a job from a webhook](integrations.md#trigger-a-job-from-a-webhook) |
| Run a job for each new ticket, row, mail or file of a system that cannot call a webhook | [Trigger a job by polling](integrations.md#trigger-a-job-by-polling) |
| Process each file a partner drops in a folder once, even with several nodes | [Trigger a job when a file lands](integrations.md#trigger-a-job-when-a-file-lands) |
| Send a job's result to an ERP or a partner API, retried until it is accepted | [Send a job's result](integrations.md#send-a-jobs-result) |

## Move from another scheduler

| I come from | Read |
| --- | --- |
| Hangfire | [Coming from Hangfire](from-hangfire.md) |
| Quartz.NET | [Coming from Quartz.NET](from-quartz.md) |
| TickerQ | [Coming from TickerQ](from-tickerq.md) |
