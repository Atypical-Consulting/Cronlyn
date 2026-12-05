@v1
Feature: Dashboard job page
  As an operator
  I want one page per job that says whether it is healthy, what holds it back, how it is scheduled and how its last runs went
  So that I can understand and fix a job in at most two clicks

  # The scenarios render the job page with bUnit through DashboardDriver as "operator@example.com", on the first node's in-memory
  # storage and scheduler. Time is a FakeTimeProvider. Alert channels are fake webhooks. Server refusals call DashboardActions in a
  # scope signed in as the user, as a circuit is.

  Background:
    Given the current time is 2026-12-05T13:44:00Z

  Scenario: The header of a failing job says since when, where it runs and what to do
    And "charge-order" takes a payload, runs on demand on the queue "payments" and alerts a fake Slack channel "ops"
    And "charge-order" was dead-lettered 3 times since 2026-12-05T13:38:00Z with the error "The card issuer declined the charge."
    When an operator opens the page of "charge-order"
    Then the page title is "charge-order" with the chip "Failing for 6 min"
    And the header says "Runs on demand · queue payments"
    And the header offers "Retry 3 dead-lettered" as its main action, then "Explain" and "Run now"
    And the last error reads "The card issuer declined the charge."

  Scenario: A job that is not failing reads Healthy
    And "rebuild-search-index" takes no payload and runs on demand on the queue "maintenance"
    And "rebuild-search-index" succeeded at 2026-12-05T13:40:00Z
    When an operator opens the page of "rebuild-search-index"
    Then the page title is "rebuild-search-index" with the chip "Healthy"
    And the page shows no last error
    And the header offers no "Explain"

  Scenario: The header of a recurring job says its schedule in words and its time zone
    And "nightly-report" runs with cron "0 2 * * *"
    When an operator opens the page of "nightly-report"
    Then the header says "Every day at 02:00 · UTC · queue default"
    And the header offers no "Run now"

  Scenario: The last error hides secrets
    And "warehouse-sync" takes no payload, runs on demand on the queue "default" and alerts a fake Slack channel "ops"
    And "warehouse-sync" was dead-lettered 1 time since 2026-12-05T13:40:00Z with the error "Login failed: Server=wh-db;User Id=sync;Password=hunter2"
    When a user with "jobs:read, jobs:write, jobs:delete, approvals:decide, audit:read" opens the page of "warehouse-sync"
    Then the last error contains "[REDACTED]" and not "hunter2"

  Scenario: The KPI row sums up the last runs
    And "import-catalog" takes no payload and runs on demand on the queue "default"
    And "import-catalog" has these executions:
      | created at           | state        | duration |
      | 2026-12-05T13:00:00Z | Succeeded    | 2 s      |
      | 2026-12-05T13:10:00Z | DeadLettered | 10 s     |
      | 2026-12-05T13:20:00Z | Succeeded    | 4 s      |
      | 2026-12-05T13:30:00Z | Skipped      |          |
      | 2026-12-05T13:42:00Z | Succeeded    | 6 s      |
    When an operator opens the page of "import-catalog"
    Then the KPI "Last run" reads "Succeeded" with "2 min ago · 6.0 s"
    And the KPI "Success rate" reads "75 %" with "last 5 runs"
    And the KPI "Duration p50" reads "4.0 s" with "p95 10 s"
    And the KPI "Dead-lettered" reads "1" with "waiting for a retry"

  Scenario: The last KPI of a recurring job is its next run
    And "nightly-report" runs with cron "0 2 * * *"
    And "nightly-report" has 2 dead-lettered executions
    When an operator opens the page of "nightly-report"
    Then the KPI "Next run" reads "in 12 h 16 min" with "2 dead-lettered"

  Scenario: Retry every dead-lettered execution of the job from its header
    And "charge-order" takes a payload and runs on demand on the queue "payments"
    And "charge-order" has 3 dead-lettered executions
    And "send-receipt" has 1 dead-lettered execution
    When an operator clicks "Retry 3 dead-lettered" on the page of "charge-order"
    Then the 3 executions of "charge-order" are enqueued with a fresh retry budget
    And the dead-lettered execution of "send-receipt" is left as it is
    And each replay is recorded in the audit log with the operator's identity
    And the header offers no "Retry 3 dead-lettered"

  Scenario: A count from 1 000 up is shortened, with the exact value on hover
    And "charge-order" takes a payload and runs on demand on the queue "payments"
    And "charge-order" has 1204 dead-lettered executions
    When an operator opens the page of "charge-order"
    Then the header offers "Retry 1.2k dead-lettered" with the tooltip "1 204"
    And the KPI "Dead-lettered" reads "1.2k" with the tooltip "1 204"

  Scenario: The retry count leaves out the executions a rule hides
    And the security maps the role "ops" to all permissions
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    And "charge-order" has 2 dead-lettered executions on the queue "payments" and 1 on the queue "billing"
    When a user in the role "ops" opens the page of "charge-order"
    Then the header offers "Retry 2 dead-lettered"
    And the KPI "Dead-lettered" reads "2" with "waiting for a retry"

  Scenario: Run a job that takes no payload now
    And "rebuild-search-index" takes no payload and runs on demand on the queue "maintenance"
    When an operator clicks "Run now" on the page of "rebuild-search-index"
    Then a new "rebuild-search-index" execution is enqueued on the queue "maintenance" without a payload
    And the audit log records "run-now" of "rebuild-search-index" by the operator

  Scenario: Run now stays visible but disabled for a job that takes a payload
    And "charge-order" takes a payload and runs on demand on the queue "payments"
    When an operator opens the page of "charge-order"
    Then "Run now" is disabled with the reason "This job takes a payload: open one of its executions and use Run again or Retry."

  Scenario: A read-only user sees neither Retry nor Run now, and the server refuses both
    And a user whose role maps to "jobs:read" only
    And "rebuild-search-index" takes no payload and runs on demand on the queue "maintenance"
    And "rebuild-search-index" has 1 dead-lettered execution
    When they open the page of "rebuild-search-index"
    Then the header offers no "Retry 1 dead-lettered" and no "Run now"
    And running "rebuild-search-index" now on the server is refused with "'run-now' needs the permission 'jobs:write', which this user does not have."
    And retrying the dead-lettered executions of "rebuild-search-index" on the server is refused with "'retry' needs the permission 'jobs:write', which this user does not have."
    And the audit log records both refusals

  Scenario: Explain the latest failure from the job page
    And "charge-order" takes a payload, runs on demand on the queue "payments" and alerts a fake Slack channel "ops"
    And "charge-order" was dead-lettered 3 times since 2026-12-05T13:38:00Z with the error "The card issuer declined the charge."
    When an operator clicks "Explain" on the page of "charge-order"
    Then the page shows a summary, the probable cause and suggested fixes for the latest dead-lettered execution of "charge-order"
    And every execution of "charge-order" is still dead-lettered

  Scenario: Why it does not run lists every check with its value
    And "rebuild-search-index" takes no payload and runs on demand on the queue "maintenance"
    And 1 live node claims every queue
    When an operator opens the page of "rebuild-search-index"
    Then "Why it does not run" says "Nothing holds it back."
    And it lists these checks:
      | check                       | status | value              |
      | Job paused                  | ok     | No                 |
      | Queue maintenance paused    | ok     | No                 |
      | Calendar                    | ok     | None               |
      | A worker that can run it    | ok     | 1 live             |
      | Concurrency and rate limits | ok     | None reached       |
      | Due                         | ok     | Runs when enqueued |

  Scenario: A paused queue holds the job back, with who paused it and why
    And "send-newsletter" takes no payload and runs on demand on the queue "emails"
    And "send-newsletter" has 1 enqueued execution
    And "alice@example.com" paused the queue "emails" at 2026-12-05T11:44:00Z with the reason "Mail provider outage"
    When an operator opens the page of "send-newsletter"
    Then "Why it does not run" says "Held back: queue emails is paused."
    And the check "Queue emails paused" is held with "The queue 'emails' is paused by alice@example.com since 2026-12-05T11:44:00Z (Mail provider outage): none of its jobs starts until it is resumed."

  Scenario: The schedule panel says how the job runs and where its schedule comes from
    And the calendar "be-holidays" holds 2026-12-25 and 2027-01-01
    And "nightly-report" runs with cron "0 2 * * *", skipping on "be-holidays"
    When an operator opens the page of "nightly-report"
    Then the schedule panel reads:
      | Runs            | Every day at 02:00 · UTC |
      | As written      | 0 2 * * *                |
      | Source          | Declared in code         |
      | Next run        | in 12 h 16 min           |
      | Last occurrence | None yet                 |
      | Calendar        | Skips on be-holidays     |
    And it offers "Trigger now", "Pause…", "Change schedule…" and "Backfill…", and no "Remove"
    And the check "Calendar" is ok with "Skips on be-holidays"
    And the check "Due" waits with "in 12 h 16 min"

  Scenario: Pause a recurring job with a reason from its schedule panel
    And "nightly-report" runs with cron "0 2 * * *"
    When an operator clicks "Pause…" on the page of "nightly-report", types the reason "Waiting for the schema migration" and clicks "Pause job"
    Then the recurring job "nightly-report" is paused by "operator@example.com" with the reason "Waiting for the schema migration"
    And the audit log records "pause" of "nightly-report" by the operator
    And the schedule panel shows the chip "Paused" and offers "Resume" instead of "Pause…"
    And "Why it does not run" says "Held back: the job is paused."

  Scenario: Backfill asks for a preview of the range first
    And "hourly-sync" runs with cron "0 * * * *"
    When an operator clicks "Backfill…" on the page of "hourly-sync" and enters the range 2026-12-05T05:00:00Z to 2026-12-05T08:00:00Z
    Then "Backfill" is disabled with the reason "Preview the range first"
    When they click "Preview"
    Then the backfill form says "The range holds 4 occurrences of hourly-sync. Backfill creates the ones that are missing."
    And "hourly-sync" has no execution
    And "Backfill" is enabled

  Scenario: The last 48 runs are bars whose height is the duration, beside the next 12 scheduled
    And "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has 60 succeeded executions, one per hour until 2026-12-05T13:00:00Z, the newest lasting 30 s and the others 10 s
    When an operator opens the page of "hourly-sync"
    Then the panel "Last 48 runs and the next 12" charts 48 bars, oldest first, coloured "Succeeded", the newest 30000 ms high and the others 10000 ms
    And each bar is a button, the newest named "Succeeded, 44 min ago, 30 s"
    And the panel shows 12 scheduled slots, the first at 2026-12-05T14:00:00Z and the last at 2026-12-06T01:00:00Z
    And the KPI "Success rate" reads "100 %" with "last 48 runs"

  Scenario: Click a run bar to open its execution
    And "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has 3 succeeded executions, one per hour until 2026-12-05T13:00:00Z, each lasting 10 s
    When an operator clicks the newest run bar on the page of "hourly-sync"
    Then the address is the page of "hourly-sync" with "run" set to the id of the execution created at 2026-12-05T13:00:00Z

  Scenario: Recent runs lists the 10 newest executions and links to all of them
    And "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has 60 succeeded executions, one per hour until 2026-12-05T13:00:00Z, each lasting 10 s
    When an operator opens the page of "hourly-sync"
    Then "Recent runs" lists 10 executions, newest first, the first created at 2026-12-05T13:00:00Z
    And each row has its actions behind its "…" button
    And each execution id reads its first 8 and last 4 characters joined by "…", the full id on hover
    And "All runs" links to the Runs list filtered by the name "hourly-sync"
