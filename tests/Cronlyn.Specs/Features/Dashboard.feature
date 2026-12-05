@v1
Feature: Dashboard
  As an operator
  I want a real-time web dashboard
  So that I can see and act on jobs without writing code

  Scenario: Mapping the dashboard without registering it says which call is missing
    Given an application that calls AddCronlyn without AddDashboard
    When it calls app.MapCronlynDashboard()
    Then startup fails with "The Cronlyn dashboard is not registered: call cronlyn.AddDashboard() in AddCronlyn."

  Scenario: Mapping the dashboard without AddCronlyn says which call is missing
    Given an application that does not call AddCronlyn
    When it calls app.MapCronlynDashboard()
    Then startup fails with "Cronlyn is not registered: call builder.Services.AddCronlyn(...) before app.MapCronlynDashboard()."

  Scenario: Pause a queue with a reason from the dashboard
    Given the current time is 2026-12-04T10:00:00Z
    And "send-newsletter" runs on the queue "emails"
    When "alice@example.com" pauses the queue "emails" on the dashboard with the reason "Mail provider outage"
    And the clock advances by 2 hours
    Then the queues panel shows "emails" as "Paused by alice@example.com 2 h ago: Mail provider outage"

  Scenario: See what needs attention on the home page
    Given "sync-invoices" has 2 dead-lettered jobs
    And the queue "emails" is paused with the reason "Mail provider outage"
    When an operator opens "/cronlyn"
    Then the "Needs attention" panel lists "sync-invoices" as failing, its 2 dead-lettered jobs, and the paused queue "emails" with its reason

  Scenario: Run a succeeded job again from the dashboard
    Given "import-catalog" succeeded after 1 attempt with the payload {"catalog":"eu"}
    When an operator clicks "Run again"
    Then a new "import-catalog" execution is enqueued with the payload {"catalog":"eu"}
    And the succeeded execution is unchanged
    And the action is recorded in the audit log with the operator's identity

  Scenario: See live job activity
    Given the dashboard is mapped at "/cronlyn"
    When a job starts, succeeds or fails
    Then the dashboard shows the new state without a page reload

  Scenario: The dashboard renders its own dialog for a lost live connection
    When the browser loads "/cronlyn"
    Then the page holds the dialog "components-reconnect-modal" and loads its script from the dashboard's static assets
    And the dialog says "Reconnecting to the server", "The connection is lost", "The server restarted", "Session paused" and "The session could not be resumed"
    And the dialog offers "Retry", "Reload the page" and "Resume"
    And the top bar's connection indicator has the labels "Reconnecting" and "Offline" next to its live one

  Scenario: See an execution's logs and progress
    Given "import-catalog" logs through ILogger and reports 40% progress
    When an operator opens the running execution
    Then its log lines and its progress appear live

  Scenario: Retry a dead-lettered job from the dashboard
    Given "sync-invoices" is dead-lettered
    When an operator clicks "Retry"
    Then a new attempt is enqueued
    And the action is recorded in the audit log with the operator's identity

  Scenario: Delete an execution from the dashboard only after confirming
    Given "sync-invoices" is dead-lettered
    When an operator clicks "Delete"
    Then the execution is still stored and the page asks "Delete for good" or "Keep it"
    When they click "Delete for good"
    Then the execution is no longer stored

  Scenario: Pause a queue from the dashboard
    Given "send-newsletter" runs on the queue "emails"
    When an operator clicks "Pause" for the queue "emails" on the dashboard
    Then the queue "emails" is paused
    And the dashboard lists the queue "emails" as paused

  Scenario: Backfill a past range from the dashboard
    Given the current time is 2026-12-04T10:00:00Z
    And "hourly-sync" runs with cron "0 * * * *"
    When an operator backfills "hourly-sync" from 2026-12-04T05:00:00Z to 2026-12-04T08:00:00Z on its page
    Then the page reports "4 executions created for 4 occurrences."
    And "hourly-sync" has one execution for each occurrence: 05:00, 06:00, 07:00 and 08:00

  Scenario: The page of a job lists each of its recurring jobs
    Given the current time is 2026-12-04T10:00:00Z
    And "sync-customer" runs with cron "0 2 * * *"
    And the recurring job "sync-customer-42" runs "sync-customer" every 45 minutes, added at runtime
    When an operator opens the page of "sync-customer"
    Then the page lists the recurring jobs "sync-customer" and "sync-customer-42"
    And "sync-customer" shows "Every day at 02:00", "Declared in code" and the next run at 2026-12-05T02:00:00Z
    And "sync-customer-42" shows "Every 45 minutes", "Added at runtime" and the next run at 2026-12-04T10:45:00Z
    And "sync-customer" says "Declared in code: a change made here lasts until the next deploy that changes the code."

  Scenario: Change the schedule of one recurring job from the dashboard
    Given the calendar "be-holidays" holds 2026-12-25 and 2027-01-01
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 2 * * *" and the payload { "customerId": 42 }, skipping "be-holidays", added at runtime
    When an operator changes the schedule of "sync-customer-42" to the cron "0 6 * * 1-5" in time zone "Europe/Brussels" on the page of "sync-customer"
    Then the recurring job "sync-customer-42" runs with cron "0 6 * * 1-5" in time zone "Europe/Brussels", the payload { "customerId": 42 } and skips on "be-holidays"
    And the audit log records "update-schedule" of "sync-customer-42" by the operator

  Scenario: An interval schedule is shown read-only with how to change it
    Given the recurring job "sync-customer-42" runs "sync-customer" every 45 minutes, added at runtime
    When an operator opens the page of "sync-customer"
    Then "sync-customer-42" has no form to change its schedule and says "Only a cron schedule can be changed here: change this one in the code or configuration that declares it, with the MCP tool schedule_job, or with AddOrUpdateRecurringAsync."
    And changing the schedule of "sync-customer-42" to the cron "0 6 * * 1-5" on the server is refused with "The dashboard changes only a cron schedule, and 'sync-customer-42' has an interval: nothing changed."
    And the recurring job "sync-customer-42" still runs every 45 minutes, without a cron

  Scenario: Remove a recurring job added at runtime from the dashboard only after confirming
    Given "sync-customer" runs with cron "0 2 * * *"
    And the recurring job "sync-customer-42" runs "sync-customer" every 45 minutes, added at runtime
    When an operator opens the page of "sync-customer"
    Then only "sync-customer-42" offers "Remove"
    When they click "Remove" for "sync-customer-42", then "Remove for good"
    Then the recurring job "sync-customer-42" no longer exists
    And the audit log records "remove-recurring" of "sync-customer-42" by the operator

  Scenario: Explain a failed job from the dashboard
    Given "sync-invoices" is dead-lettered
    When an operator clicks "Explain"
    Then the page shows a summary, the probable cause and suggested fixes

  Scenario: Protect the dashboard with the application's authentication
    Given the security maps the role "ops-admin" to "jobs:read, jobs:write"
    When an anonymous user opens "/cronlyn"
    Then access is denied

  Scenario: Deny remote access when no security is configured
    Given no security is configured
    When a request to "/cronlyn" comes from a non-local address
    Then access is denied

  Scenario: Read-only role
    Given a user whose role maps to "jobs:read" only
    When they open a job
    Then they can see its history
    But the "Retry", "Cancel", "Delete", "Trigger", "Pause", "Resume" and "Change schedule" actions are hidden
    And calling those actions directly on the server is refused

  Scenario: Search and filter executions
    Given these executions:
      | job            | state    | queue   | created at           |
      | import-catalog | Enqueued | default | 2026-12-04T08:00:00Z |
      | import-catalog | Enqueued | bulk    | 2026-12-04T09:30:00Z |
      | import-catalog | Skipped  | bulk    | 2026-12-04T09:40:00Z |
      | sync-invoices  | Enqueued | bulk    | 2026-12-04T09:50:00Z |
    When an operator filters the executions by name "import-catalog", state "Enqueued", queue "bulk" and created between 09:00 and 10:00
    Then only the execution of "import-catalog" created at 09:30 is listed
    And the page's address carries the filter
    And a viewer who opens that address sees the same execution only

  Scenario: Find the executions of one order by tag
    Given these executions:
      | job          | state     | tags                   |
      | charge-order | Succeeded | order=981, customer=42 |
      | send-receipt | Enqueued  | order=981              |
      | charge-order | Succeeded | order=982, customer=42 |
    When an operator filters the executions by the tag "order:981"
    Then exactly the executions of "charge-order" and "send-receipt" tagged "order" = "981" are listed, each showing its tags
    And the page's address carries the filter as "tag=order:981"
    When the operator clicks the tag "customer:42" of the "charge-order" execution
    Then the list is filtered by the tags "order:981" and "customer:42" and shows only that execution

  Scenario: Retry every dead-lettered job that matches a filter from the dashboard
    Given these dead-lettered jobs:
      | job                   | dead-lettered at     |
      | sync-invoices         | 2026-12-04T10:00:00Z |
      | sync-invoices         | 2026-12-04T12:00:00Z |
      | send-invoice-reminder | 2026-12-04T12:10:00Z |
      | sync-invoices         | 2026-12-04T12:30:00Z |
    When an operator filters the executions by name "sync-invoices", state "DeadLettered" and created between 11:00 and 13:00
    And they click "Retry all"
    Then 2 jobs are replayed with a fresh retry budget
    And the other dead-lettered jobs are left as they are
    And each replay is recorded in the audit log with the operator's identity

  Scenario: See the audit log
    Given "sync-invoices" is dead-lettered
    And an operator retried "sync-invoices" from the dashboard
    And the agent paused "nightly-report" through MCP
    When an operator opens the audit page
    Then the MCP pause is listed first, then the dashboard retry
    And each entry shows its time, actor identity, source, action, target and result

  Scenario: Filter and page through the audit log
    Given the audit log holds 120 entries by "alice@example.com" from the dashboard and 5 by "test-agent" from MCP
    When a viewer opens the audit page filtered by actor "alice@example.com" and source "dashboard"
    Then at most 50 entries are listed, all by "alice@example.com" from the dashboard, newest first, with a link to the next page
    When they follow the next-page links to the last page
    Then they have seen the 120 entries once each

  Scenario Outline: Execution logs in the dashboard hide secrets
    Given an execution whose log line, logged exception and attempt error contain a connection string with a password
    When a user with "<permissions>" opens the execution
    Then the password is replaced by "[REDACTED]"

    Examples:
      | permissions                                                      |
      | jobs:read                                                        |
      | jobs:read, jobs:write, jobs:delete, approvals:decide, audit:read |

  Scenario Outline: Show payloads only to users who can change jobs
    Given "charge-order" was enqueued with the payload {"customer":"jane@example.com"}
    When a user with "<permissions>" opens the execution of "charge-order"
    Then the payload reads <payload>

    Examples:
      | permissions           | payload                         |
      | jobs:read             | [REDACTED]                      |
      | jobs:read, jobs:write | {"customer":"jane@example.com"} |

  Scenario: Redact secrets in the audit log
    Given an audit entry whose arguments contain a connection string with a password
    When an operator opens the audit page
    Then the password is replaced by "[REDACTED]"

  Scenario: See the LLM cost of an execution and of the day
    Given the model alias "default" costs 2.50 EUR per million input tokens and 10 EUR per million output tokens
    And "summarize-ticket" has run 2 times today, using 1000 input tokens and 200 output tokens each time
    When an operator opens the dashboard
    Then the dashboard shows 0.009 EUR spent on LLM calls today
    And the page of each of those executions shows its cost, 0.0045 EUR, and its tokens, 1000 in and 200 out

  @v2
  Scenario: Approve an agent's approval request from the dashboard
    Given an approval request for "delete_job" on "nightly-report" is pending
    When an approver opens it and clicks "Approve" with the comment "OK"
    Then the request is approved with the approver's identity and the comment

  @v2
  Scenario: Reject a workflow's approval request from the dashboard
    Given the workflow is waiting for approval
    When an approver opens it and clicks "Reject" with the comment "Not this week"
    Then the request is rejected with the approver's identity and the comment
    And the workflow records "Rejected"

  Scenario: The audit page hides entries for jobs a rule refuses
    Given the security maps the role "ops" to all permissions
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    And "charge-card" in the queue "billing" is dead-lettered
    And "sync-invoices" in the queue "default" is dead-lettered
    And both jobs were retried from code
    When a user in the role "ops" opens the audit page
    Then the page lists the retry of "sync-invoices" but not the retry of "charge-card"
    And "Retry all" on the dead-lettered jobs counts "sync-invoices" only

  Scenario: Link the dashboard from the Aspire dashboard
    Given an Aspire AppHost with a resource "worker" listening on "http://localhost:5080" and "https://localhost:7080"
    When the AppHost calls WithCronlynDashboard() on "worker"
    Then the Aspire dashboard links "Cronlyn dashboard" to "http://localhost:5080/cronlyn" and "https://localhost:7080/cronlyn" on "worker"

  Scenario: See the tags and the run report of an execution
    Given an execution of "import-catalog" tagged "batch" = "2026-12-04" whose attempt 1 reported the summary "Imported 1200 rows, skipped 3" and the metrics "rows" = 1200 and "skipped" = 3
    When an operator opens the execution
    Then its page shows the tag "batch: 2026-12-04"
    And attempt 1 shows the summary "Imported 1200 rows, skipped 3" and the metrics "rows 1200" and "skipped 3"

  Scenario: See the alert channels and a failing job, and send a test alert
    Given a Slack channel "ops" and a webhook channel "pager" with fake webhooks
    And "sync-invoices" has an open "Failing" incident sent to "ops"
    When a user with "jobs:read" opens the dashboard home page
    Then the "Needs attention" panel lists the "Failing" item "sync-invoices is failing" with the time it started
    And the Alerts panel lists the channels "ops" (Slack) and "pager" (Webhook) without their URLs
    And it shows no "Send test alert" button
    When a user with "jobs:read, jobs:write" clicks "Send test alert" for "pager"
    Then the "pager" webhook has received 1 test message
    And the action is recorded in the audit log as "send-test-alert" with the target "pager" and the user's identity
