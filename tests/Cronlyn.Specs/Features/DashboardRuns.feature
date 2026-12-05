@v1
Feature: Dashboard runs and dead letters
  As an operator
  I want every execution and every dead letter on pages of their own, with filters, a view by error and bulk retry or cancel
  So that I can clear an incident from one page without writing a script

  # bUnit over a TestHost (DashboardDriver), in-memory storage, FakeTimeProvider at 2026-12-05T13:40:00Z.

  Background:
    Given the dashboard clock reads 2026-12-05T13:40:00Z
    Given a dashboard user with "jobs:read, jobs:write"

  Scenario: Runs lists every execution newest first, with its job, id, state, queue, attempt, age and duration
    And these executions:
      | job             | state        | error code             | queue   | attempt | created at | started at | finished at  |
      | import-catalog  | Succeeded    |                        | bulk    | 1       | 13:30:00   | 13:30:00   | 13:30:12     |
      | extract-invoice | DeadLettered | CRN-LLM-INVALID-OUTPUT | default | 3       | 13:35:00   | 13:35:00   | 13:35:04.200 |
    When the user opens "/cronlyn/runs"
    Then the page title is "Runs" with the line "Every execution in storage, newest first."
    And the rows are "extract-invoice" then "import-catalog"
    And the "extract-invoice" row shows the state "Dead-lettered" with the code "CRN-LLM-INVALID-OUTPUT", the queue "default", the attempt "3", created "5 min ago" and the duration "4.2 s"
    And the "import-catalog" row shows the state "Succeeded", the queue "bulk", the attempt "1", created "10 min ago" and the duration "12 s"
    And the job name "extract-invoice" links to "/cronlyn/jobs/extract-invoice"
    And the execution id of "extract-invoice" reads its first 8 and last 4 characters joined by "…" and links to "/cronlyn/runs?run=" followed by its id

  Scenario: The state tabs count executions through Humanizer, with the exact value on hover
    And 2400 succeeded executions of "heartbeat"
    And 3 dead-lettered executions of "sync-invoices"
    When the user opens "/cronlyn/runs"
    Then the tab "All" shows "2.4k" with the tooltip "2 403"
    And the tab "Succeeded" shows "2.4k" with the tooltip "2 400" and links to "/cronlyn/runs?state=Succeeded"
    And the tab "Dead-lettered" shows "3" with no tooltip and links to "/cronlyn/dead-letters"
    And the tab "Running" shows "0"

  Scenario: The state tabs keep the rest of the filter
    When the user opens "/cronlyn/runs?queue=bulk&tag=order:981"
    Then the tab "Enqueued" links to "/cronlyn/runs?state=Enqueued&queue=bulk&tag=order:981"
    And the tab "Dead-lettered" links to "/cronlyn/dead-letters?queue=bulk&tag=order:981"

  Scenario: Filter by queue and creation range, and share the address
    And these executions:
      | job            | state    | queue   | created at |
      | import-catalog | Enqueued | bulk    | 09:30:00   |
      | import-catalog | Enqueued | default | 09:40:00   |
      | import-catalog | Enqueued | bulk    | 10:30:00   |
    When the user picks the queue "bulk" and the creation range 2026-12-05T09:00 to 2026-12-05T10:00 in the filter bar
    Then the address is "/cronlyn/runs?queue=bulk&from=2026-12-05T09:00&to=2026-12-05T10:00"
    And only the execution created at 09:30:00 is listed
    And a viewer with "jobs:read" who opens that address sees the same execution only

  Scenario: Page through executions 50 at a time
    And 120 enqueued executions of "send-welcome-email", created one second apart
    When the user opens "/cronlyn/runs"
    Then 50 rows are listed and the footer reads "Showing 50 of 120"
    When the user follows "Older" twice
    Then 20 rows are listed and there is no "Older" link
    And the 120 executions were each listed once

  Scenario: Dead letters lists only dead-lettered executions, by execution or by error
    And these executions:
      | job           | state        |
      | sync-invoices | DeadLettered |
      | heartbeat     | Succeeded    |
    When the user opens "/cronlyn/dead-letters"
    Then the page title is "Dead letters" with the line "Executions that used every attempt. Retry puts them back in their queue."
    And only the "sync-invoices" execution is listed
    And the segmented control shows "By execution" as current and "By error" linking to "/cronlyn/dead-letters?view=errors"
    And the banner reads "1 dead-lettered match this filter, not only this page." with the button "Retry all 1"

  Scenario: By error groups dead letters by the error of each job's newest dead letter
    And these dead-lettered executions:
      | job             | queue   | dead-lettered at | error code             | exception type                       | message                                                                  |
      | sync-invoices   | default | 13:00:00         |                        | System.Net.Http.HttpRequestException | The bank feed is unavailable.                                            |
      | sync-invoices   | default | 13:10:00         |                        | System.Net.Http.HttpRequestException | The bank feed is unavailable.                                            |
      | sync-invoices   | default | 13:20:00         |                        | System.Net.Http.HttpRequestException | The bank feed is unavailable.                                            |
      | charge-card     | default | 12:50:00         |                        | System.Net.Http.HttpRequestException | The payment gateway refused the connection.                              |
      | extract-invoice | default | 13:05:00         | CRN-LLM-INVALID-OUTPUT | Cronlyn.CronlynException             | The model's output did not match the InvoiceFields schema after 3 calls. |
      | extract-invoice | default | 13:15:00         | CRN-LLM-INVALID-OUTPUT | Cronlyn.CronlynException             | The model's output did not match the InvoiceFields schema after 3 calls. |
    When the user opens "/cronlyn/dead-letters?view=errors"
    Then the groups are, in this order:
      | error                  | executions | jobs                       | why                                                                      | since      | action  |
      | HttpRequestException   | 4          | sync-invoices, charge-card | The bank feed is unavailable.                                            | 50 min ago | Retry 4 |
      | CRN-LLM-INVALID-OUTPUT | 2          | extract-invoice            | The model's output did not match the InvoiceFields schema after 3 calls. | 35 min ago | Retry 2 |
    And the error "HttpRequestException" has the tooltip "System.Net.Http.HttpRequestException"
    And the footer reads "2 errors · 6 dead-lettered"

  Scenario: A group dates from its first dead letter to finish, not from its first created
    And these dead-lettered executions:
      | job           | queue   | created at | dead-lettered at | error code | exception type                       | message                       |
      | sync-invoices | default | 12:00:00   | 13:30:00         |            | System.Net.Http.HttpRequestException | The bank feed is unavailable. |
      | sync-invoices | default | 12:30:00   | 13:00:00         |            | System.Net.Http.HttpRequestException | The bank feed is unavailable. |
    When the user opens "/cronlyn/dead-letters?view=errors"
    Then the groups are, in this order:
      | error                | executions | jobs          | why                           | since      | action  |
      | HttpRequestException | 2          | sync-invoices | The bank feed is unavailable. | 40 min ago | Retry 2 |

  Scenario: Retry one error group, then cancel exactly the retried jobs from the toast
    And 3 dead-lettered executions of "sync-invoices" and 1 of "charge-card", each with the exception "System.Net.Http.HttpRequestException"
    And 2 dead-lettered executions of "extract-invoice" with the code "CRN-LLM-INVALID-OUTPUT"
    When the user opens "/cronlyn/dead-letters?view=errors" and clicks "Retry 4"
    Then the 4 executions of "sync-invoices" and "charge-card" are "Enqueued" with a fresh retry budget
    And the 2 executions of "extract-invoice" are still "DeadLettered"
    And the audit log holds 4 "retry" entries from the source "dashboard" by the user, one per retried execution
    And the toast reads "Retried 4 dead-lettered of the jobs last failing with HttpRequestException." with the button "Cancel them"
    When the user clicks "Cancel them" in the toast
    Then the 4 executions of "sync-invoices" and "charge-card" are "Cancelled"
    And the 2 executions of "extract-invoice" are still "DeadLettered"
    And the toast reads "Cancelled the 4 retried: sync-invoices, charge-card."

  Scenario: By error keeps the filter of the page
    And 2 dead-lettered executions of "sync-invoices" in the queue "default" and 3 of "charge-card" in the queue "billing", each with the exception "System.Net.Http.HttpRequestException"
    When the user opens "/cronlyn/dead-letters?view=errors&queue=billing" and clicks "Retry 3"
    Then the 3 executions of "charge-card" are "Enqueued"
    And the 2 executions of "sync-invoices" are still "DeadLettered"

  Scenario: Retry the selected rows, skipping the ones that cannot be retried
    And these executions:
      | job           | state        | created at |
      | sync-invoices | DeadLettered | 13:20:00   |
      | heartbeat     | Succeeded    | 13:30:00   |
    When the user opens "/cronlyn/runs" and ticks both rows
    Then the selection bar reads "2 selected" with the buttons "Retry", "Cancel" and "Clear"
    When the user clicks "Retry" in the selection bar
    Then the "sync-invoices" execution is "Enqueued" and the "heartbeat" execution is still "Succeeded"
    And the toast reads "Retried 1 execution; 1 could not be retried." with the button "Cancel them"

  Scenario: Retry every execution that matches the filter, in pages of 50 with progress
    And 120 dead-lettered executions of "sync-invoices", created one second apart
    And 5 dead-lettered executions of "charge-card"
    When the user opens "/cronlyn/dead-letters?name=sync-invoices" and ticks the box that selects every row shown
    Then the selection bar reads "50 selected" with the link "Select all 120 that match this filter"
    When the user clicks "Select all 120 that match this filter"
    Then the selection bar reads "All 120 matching executions selected"
    When the user clicks "Retry" in the selection bar
    Then the toast showed "Retrying 120 · 50 done", "Retrying 120 · 100 done" and "Retrying 120 · 120 done", each with its progress bar and a "Stop" button
    And the 120 executions of "sync-invoices" are "Enqueued"
    And the 5 executions of "charge-card" are still "DeadLettered"
    And the audit log holds 120 "retry" entries from the source "dashboard" by the user
    And the toast reads "Retried 120 executions in 3 pages of 50." with the button "Cancel them"

  Scenario: Stop a bulk retry between two pages
    And 120 dead-lettered executions of "sync-invoices", created one second apart
    When the user opens "/cronlyn/dead-letters" and clicks "Retry all 120"
    And the user clicks "Stop" once the toast reads "Retrying 120 · 50 done"
    Then the 50 oldest executions of "sync-invoices" are "Enqueued"
    And the other 70 are still "DeadLettered"
    And the toast reads "Stopped after 50 of 120. The other 70 are unchanged." with the button "Cancel them"

  Scenario: Cancel every matching execution, then retry exactly those from the toast
    And 60 enqueued executions of "send-welcome-email", created one second apart
    And 5 cancelled executions of "send-welcome-email" created the day before
    When the user opens "/cronlyn/runs?state=Enqueued&name=send-welcome-email", selects every row shown, then all 60 that match, and clicks "Cancel" in the selection bar
    Then the 60 enqueued executions are "Cancelled"
    And the toast reads "Cancelled 60 executions in 2 pages of 50." with the button "Retry them"
    When the user clicks "Retry them" in the toast
    Then the 60 executions cancelled by the bulk run are "Enqueued"
    And the 5 executions cancelled the day before are still "Cancelled"

  Scenario: A bulk action with nothing it applies to changes nothing
    And 3 succeeded executions of "heartbeat"
    When the user opens "/cronlyn/runs?state=Succeeded", selects every row shown, then every match, and clicks "Retry" in the selection bar
    Then the toast reads "No matching execution can be retried."
    And the 3 executions of "heartbeat" are still "Succeeded"
    And the audit log holds no "retry" entry

  Scenario: A user without jobs:write sees no bulk action, and the server refuses one
    And a dashboard user with "jobs:read" only
    And 3 dead-lettered executions of "sync-invoices" with the exception "System.Net.Http.HttpRequestException"
    When the user opens "/cronlyn/dead-letters"
    Then no row has a checkbox and there is no "Retry all" button
    When the user opens "/cronlyn/dead-letters?view=errors"
    Then the group "HttpRequestException" has no "Retry" button
    When the user's circuit calls the bulk retry of the dead letters of "sync-invoices" directly
    Then it is refused with "'retry' needs the permission 'jobs:write', which this user does not have."
    And the audit log records that refusal for the user from the source "dashboard"
    And the 3 executions of "sync-invoices" are still "DeadLettered"

  Scenario: Rules for single jobs hide counts and jobs, and a bulk retry skips what they refuse
    And the security maps the role "ops" to all permissions
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    And a dashboard user in the role "ops"
    And 2 dead-lettered executions of "sync-invoices" in the queue "default" and 3 of "charge-card" in the queue "billing", each with the exception "System.Net.Http.HttpRequestException"
    When the user opens "/cronlyn/dead-letters?view=errors"
    Then the group "HttpRequestException" lists the job "sync-invoices" only, with no execution count, and its button reads "Retry"
    When the user clicks "Retry" on the group "HttpRequestException"
    Then the 2 executions of "sync-invoices" are "Enqueued"
    And the 3 executions of "charge-card" are still "DeadLettered"
    When the user opens "/cronlyn/runs"
    Then no state tab shows a count

  Scenario: A tenant rule hides another tenant's execution on Runs, behind ?run= and in the command palette
    And the security maps the role "acme" to all permissions
    And an Authorize rule lets the role "acme" see only the tenant "acme"
    And a dashboard user in the role "acme"
    And a succeeded execution of "import-order" for the tenant "acme" and one of "send-report" for the tenant "globex"
    When the user opens "/cronlyn/runs"
    Then only the "import-order" execution is listed
    When the user opens "/cronlyn/runs?run=" followed by the id of the "send-report" execution
    Then the execution sheet says "Execution not found: it was deleted, purged by retention, or you may not see it."
    When a user in the role "acme" opens the command palette and types "send-report"
    Then it says "No match"
