@v1
Feature: Dashboard execution sheet
  As an operator
  I want one execution's details in a side sheet over the page I came from
  So that I can see why it failed, act on it and go back to my list without losing my place

  # The scenarios render the execution sheet (ExecutionSheet) and the job page with bUnit through DashboardDriver as
  # "operator@example.com", on the first node's in-memory storage and scheduler. Executions and attempts are written through
  # IJobStorage. Addresses are requested from the dashboard hosted on a TestServer and read in the prerendered HTML.
  # Time is a FakeTimeProvider. Toasts are read from DaisyBlazor's ISnackbar. Server refusals call DashboardActions in a scope
  # signed in as the user, as a circuit is.

  Background:
    Given the current time is 2026-12-05T13:44:00Z

  Scenario: The sheet names the execution, its state, its error and where it ran
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "charge-order" on the queue "payments" was created at 2026-12-05T13:38:00Z
    And it ran 1 attempt on the node "worker-a41c07" from 2026-12-05T13:38:02Z to 2026-12-05T13:38:08Z, which failed with the error code "CRN-PAY-DECLINED" and dead-lettered it
    When an operator opens the sheet of that execution
    Then the sheet title is "0193a4f2…9c1d" under "charge-order · execution"
    And the sheet shows the chip "Dead-lettered" and the error "CRN-PAY-DECLINED"
    And the sheet lists:
      | Execution id | 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d |
      | Queue        | payments                         |
      | Worker       | worker-a41c07                    |
      | Created      | 6 min ago                        |
      | Duration     | 6.0 s                            |
    And "Open job" links to the page of "charge-order"

  Scenario: A recent run opens the sheet over the job page, and the address keeps it
    And "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has 3 succeeded executions, one per hour until 2026-12-05T13:00:00Z, each lasting 10 s
    When an operator clicks the id of the newest execution in "Recent runs" on the page of "hourly-sync"
    Then the address is the page of "hourly-sync" with "run" set to the id of that execution
    And requesting that address shows the page of "hourly-sync" with the sheet of that execution over it

  Scenario: The address of an execution opens its sheet over its job page
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "charge-order" on the queue "payments" was created at 2026-12-05T13:38:00Z
    When an operator requests "/cronlyn/executions/0193a4f2c1d84e6f9b2a7c3d5e8f9c1d"
    Then the response shows the page of "charge-order" with the sheet of execution "0193a4f2…9c1d" over it

  Scenario: Closing the sheet goes back to the page under it
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "charge-order" on the queue "payments" was created at 2026-12-05T13:38:00Z
    When an operator at "jobs/charge-order?run=0193a4f2c1d84e6f9b2a7c3d5e8f9c1d" closes the sheet
    Then the address is "jobs/charge-order"
    When an operator at "executions/0193a4f2c1d84e6f9b2a7c3d5e8f9c1d" closes the sheet
    Then the address is "jobs/charge-order"

  Scenario Outline: The actions follow the state, and one that does not apply says why
    And a <state> execution of "sync-invoices"
    When an operator opens the sheet of that execution
    Then the sheet offers "<actions>" in this order
    And "<disabled>" is disabled with the reason "<reason>"

    Examples:
      | state         | actions                                  | disabled | reason                                               |
      | Dead-lettered | Retry, Cancel, Delete, Explain, Open job | Cancel   | A dead-lettered execution has nothing left to cancel |
      | Running       | Retry, Cancel, Delete, Open job          | Retry    | A running execution cannot be retried                |
      | Succeeded     | Run again, Cancel, Delete, Open job      | Cancel   | A succeeded execution has nothing left to cancel     |

  Scenario: Retry from the sheet, then take it back from the toast
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "sync-invoices" was dead-lettered at 2026-12-05T13:40:00Z
    When an operator clicks "Retry" in the sheet of that execution
    Then the execution is enqueued
    And the sheet stays open with the chip "Enqueued"
    And the toast says "Retried execution 0193a4f2 of sync-invoices." and offers "Cancel it"
    When they click "Cancel it" in the toast
    Then the execution is cancelled
    And the audit log records "retry" then "cancel" of that execution by the operator

  Scenario: Deleting from the sheet closes it and says what was deleted
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "sync-invoices" was dead-lettered at 2026-12-05T13:40:00Z
    When an operator at "jobs/sync-invoices?run=0193a4f2c1d84e6f9b2a7c3d5e8f9c1d" clicks "Delete" then "Delete for good" in the sheet
    Then the execution is no longer stored
    And the address is "jobs/sync-invoices"
    And the toast says "Deleted execution 0193a4f2 of sync-invoices." and offers no action

  Scenario: A read-only user sees Explain and Open job only, and the server refuses the rest
    And a user whose role maps to "jobs:read" only
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "sync-invoices" was dead-lettered at 2026-12-05T13:40:00Z
    When they open the sheet of that execution
    Then the sheet offers "Explain, Open job" in this order
    And retrying that execution on the server is refused with "'retry' needs the permission 'jobs:write', which this user does not have."
    And cancelling that execution on the server is refused with "'cancel' needs the permission 'jobs:write', which this user does not have."
    And the audit log records both refusals

  Scenario: Delete is hidden from a user without jobs:delete, and the server refuses it
    And the security maps the role "writer" to "jobs:read, jobs:write"
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "sync-invoices" was dead-lettered at 2026-12-05T13:40:00Z
    When a user in the role "writer" opens the sheet of that execution
    Then the sheet offers "Retry, Cancel, Explain, Open job" in this order
    And deleting that execution on the server is refused with "'delete' needs the permission 'jobs:delete', which this user does not have."
    And the audit log records the refusal

  Scenario: The timeline shows the wait, each attempt and the backoff, beside the progress
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "sync-invoices" on the queue "default" was created at 2026-12-05T13:38:00Z
    And it has these attempts:
      | attempt | started              | finished             | outcome |
      | 1       | 2026-12-05T13:38:02Z | 2026-12-05T13:38:05Z | Failed  |
      | 2       | 2026-12-05T13:38:07Z | 2026-12-05T13:38:10Z | Failed  |
      | 3       | 2026-12-05T13:38:14Z |                      |         |
    And it reports 40% progress
    When an operator opens the sheet of that execution
    Then the timeline reads:
      | Waiting in queue    | 2.0 s   |
      | Attempt 1 · failed  | 3.0 s   |
      | Backoff             | 2.0 s   |
      | Attempt 2 · failed  | 3.0 s   |
      | Backoff             | 4.0 s   |
      | Attempt 3 · running | running |
    And the sheet shows "Progress" at "40 %"
    And the logs are marked "live" and "UTC · secrets redacted"

  Scenario: Log lines show their UTC time and their level
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "sync-invoices" was dead-lettered at 2026-12-05T13:40:00Z
    And it logged these lines:
      | at                   | level       | message                              |
      | 2026-12-05T13:38:02Z | Information | Attempt 1 started on worker-a41c07   |
      | 2026-12-05T13:38:05Z | Error       | The card issuer declined the charge. |
      | 2026-12-05T13:38:06Z | Warning     | Retrying in 2 s                      |
    When an operator opens the sheet of that execution
    Then the logs read:
      | 13:38:02 | Info  | Attempt 1 started on worker-a41c07   |
      | 13:38:05 | Error | The card issuer declined the charge. |
      | 13:38:06 | Warn  | Retrying in 2 s                      |
    And the logs are not marked "live"

  Scenario: The LLM section shows each attempt's model, tokens and estimated cost
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "summarize-ticket" has these attempts that called a model:
      | attempt | outcome   | model   | input tokens | output tokens | estimated cost |
      | 1       | Failed    | default | 800          | 200           | 0.004 EUR      |
      | 2       | Succeeded | default | 960          | 300           | 0.0054 EUR     |
    When an operator opens the sheet of that execution
    Then the LLM section reads:
      | Attempt 1 | default | 800 in · 200 out  | 0.004 EUR estimated  |
      | Attempt 2 | default | 960 in · 300 out  | 0.0054 EUR estimated |
      | Total     |         | 1.8k in · 500 out | 0.0094 EUR estimated |
    And the total input tokens "1.8k" have the tooltip "1 760"

  Scenario: The stack trace is folded, with short file paths until asked
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "sync-invoices" was dead-lettered at 2026-12-05T13:40:00Z by an attempt that threw:
      """
      System.IO.IOException: The invoice share is not reachable.
         at Shop.Billing.SyncInvoices.ExecuteAsync(JobContext context, CancellationToken cancellationToken) in /home/ci/src/Shop/Billing/SyncInvoices.cs:line 42
      """
    When an operator opens the sheet of that execution
    Then the sheet shows the error "IOException"
    And the folded "Stack trace" contains "in …/Billing/SyncInvoices.cs:line 42"
    When they click "Show full file paths"
    Then the "Stack trace" contains "in /home/ci/src/Shop/Billing/SyncInvoices.cs:line 42" and offers "Cut file paths"

  Scenario: A tag adds itself to the Runs filter
    And the execution 0193a4f2c1d84e6f9b2a7c3d5e8f9c1d of "charge-order" is tagged "order" = "981" and "customer" = "42"
    When an operator at "runs?tag=order:981&run=0193a4f2c1d84e6f9b2a7c3d5e8f9c1d" reads the sheet
    Then the tag "customer: 42" links to the Runs list filtered by the tags "order:981" and "customer:42"
    When an operator at "jobs/charge-order?run=0193a4f2c1d84e6f9b2a7c3d5e8f9c1d" reads the sheet
    Then the tag "customer: 42" links to the Runs list filtered by the tag "customer:42"
