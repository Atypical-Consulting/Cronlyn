@v1
Feature: Dashboard schedules and alerts pages
  As an operator
  I want a Schedules page and an Alerts page in the dashboard
  So that I can read every recurring job's schedule in plain words, run one now, and check that each alert channel works

  # bUnit renders the pages through DashboardDriver against the in-memory storage; alert channels post to FakeAlertEndpoints,
  # which answers HTTP 200 unless a step says otherwise; time is a FakeTimeProvider.

  Background:
    Given the current time is 2026-12-04T10:00:00Z

  Scenario: List every recurring job, soonest first, with its schedule in plain words
    Given "crm-sync" runs with cron "*/5 * * * *"
    And "cleanup" runs with cron "0 3 * * *" in time zone "Europe/Paris"
    And the recurring job "sync-customer-42" runs "sync-customer" every 45 minutes, added at runtime
    When an operator opens the Schedules page
    Then the schedules table lists "crm-sync", "sync-customer-42" and "cleanup", in that order
    And "crm-sync" runs "Every 5 minutes", written "*/5 * * * *", in the time zone "UTC"
    And "sync-customer-42" runs "Every 45 minutes", written "every 00:45:00", in the time zone "UTC"
    And "cleanup" runs "Every day at 03:00", written "0 3 * * *", in the time zone "Europe/Paris"
    And the words of "cleanup" carry the tooltip "0 3 * * * (Europe/Paris)"

  Scenario: Show the next run relative, the exact UTC time on hover, and the local time an hour or more ahead
    Given "crm-sync" runs with cron "*/5 * * * *"
    And "cleanup" runs with cron "0 3 * * *" in time zone "Europe/Paris"
    When an operator opens the Schedules page
    Then "crm-sync" shows the next run "in 5 min" with the title "2026-12-04 10:05:00 UTC" and no local time
    And "cleanup" shows the next run "in 16 h" with the title "2026-12-05 02:00:00 UTC" and the local time "Sat 5 Dec, 03:00"
    When the clock advances by 3 minutes
    Then "crm-sync" shows the next run "in 2 min"

  Scenario: Show the job type and the source of each recurring job, and link to its page
    Given "sync-customer" runs with cron "0 2 * * *"
    And the recurring job "sync-customer-42" runs "sync-customer" every 45 minutes, added at runtime
    And the recurring job "ledger-close" runs "ledger-close" with cron "0 */4 * * *", from configuration
    When an operator opens the Schedules page
    Then "sync-customer" shows "Declared in code" and no job type
    And "sync-customer-42" shows the job type "sync-customer" and "Added at runtime"
    And "ledger-close" shows "From configuration" and no job type
    And "sync-customer-42" links to "jobs/sync-customer-42"

  Scenario: Open the Schedules page filtered on a job name, and clear the filter
    Given "crm-sync" runs with cron "*/5 * * * *"
    And "sync-customer" runs with cron "0 2 * * *"
    And the recurring job "sync-customer-42" runs "sync-customer" every 45 minutes, added at runtime
    When an operator opens "/cronlyn/schedules?name=sync-customer"
    Then the schedules table lists "sync-customer-42" and "sync-customer", in that order
    And the filter chip says "name: sync-customer"
    When they clear the filter chip
    Then the address is "/cronlyn/schedules"
    And the schedules table lists "crm-sync", "sync-customer-42" and "sync-customer", in that order
    And no filter chip is shown

  Scenario: A paused recurring job says who paused it, when and why; an ended one says Ended
    Given "crm-sync" runs with cron "*/5 * * * *"
    And "nightly-report" runs with cron "0 2 * * *"
    And "alice@example.com" paused the recurring job "nightly-report" from the dashboard with the reason "Waiting for the schema migration"
    And the recurring job "migrate-once" runs "migrate-data" with cron "0 9 * * *", at most 1 occurrence, which has run
    When the clock advances by 2 hours
    And an operator opens the Schedules page
    Then the schedules table lists "crm-sync", "nightly-report" and "migrate-once", in that order
    And "nightly-report" shows "Paused" with the title "Paused by alice@example.com 2 h ago: Waiting for the schema migration"
    And "migrate-once" shows "Ended" and no next run

  Scenario: Run a recurring job now from the Schedules page, then cancel that execution
    Given "crm-sync" runs with cron "*/5 * * * *"
    When "alice@example.com" clicks "Run now" for "crm-sync" on the Schedules page
    Then 1 "crm-sync" execution is enqueued
    And the toast says "Triggered crm-sync now." and offers "Cancel it"
    And the audit log records "trigger" of "crm-sync" by "alice@example.com"
    And "crm-sync" still shows the next run "in 5 min"
    When they click "Cancel it" in the toast
    Then that "crm-sync" execution is cancelled
    And the audit log records "cancel" of that execution by "alice@example.com"

  Scenario: A reader sees the schedules without Run now, and the server refuses it
    Given "crm-sync" runs with cron "*/5 * * * *"
    When "bob@example.com" with "jobs:read" opens the Schedules page
    Then the schedules table lists "crm-sync"
    And it shows no "Run now" button
    And triggering "crm-sync" on the server as "bob@example.com" is refused with "'trigger' needs the permission 'jobs:write', which this user does not have."
    And the audit log records the refused "trigger" of "crm-sync" by "bob@example.com"
    And no "crm-sync" execution is enqueued

  Scenario: List the alert channels by name and type, with the jobs they alert, never their URLs
    Given the alert channels Slack "ops", Teams "payments-oncall" and webhook "pager", with fake webhooks
    And the default alert channel is "ops"
    And "fraud-check" and "ledger-close" send their alerts to "payments-oncall"
    When a user with "jobs:read" opens the Alerts page
    Then the channels table lists, in that order:
      | Channel         | Type    | Alerts for                  |
      | ops             | Slack   | every job (default channel) |
      | payments-oncall | Teams   | fraud-check, ledger-close   |
      | pager           | Webhook | No job                      |
    And the page shows none of the channels' URLs, hosts or paths
    And it says "Webhook URLs are secrets: they stay in memory and are never shown here."
    And it links "Needs attention" to the overview

  Scenario: Send a test alert and see the channel's answer
    Given a Slack channel "ops" and a webhook channel "pager" with fake webhooks
    When a user with "jobs:read, jobs:write" clicks "Send test alert" for "pager" on the Alerts page
    Then the "pager" webhook has received 1 test message
    And the toast says "Test alert posted to pager."
    And the action is recorded in the audit log as "send-test-alert" with the target "pager" and the user's identity

  Scenario: A channel that refuses the test alert shows its answer verbatim
    Given a Slack channel "ops" and a webhook channel "pager" with fake webhooks
    And the "pager" fake webhook answers HTTP 500
    When a user with "jobs:read, jobs:write" clicks "Send test alert" for "pager" on the Alerts page
    Then the page shows the error "The alert channel 'pager' answered HTTP 500."
    And the audit log records the failed "send-test-alert" of "pager" with the result "The alert channel 'pager' answered HTTP 500."

  Scenario: A reader sees the channels without Send test alert, and the server refuses it
    Given a Slack channel "ops" and a webhook channel "pager" with fake webhooks
    When a user with "jobs:read" opens the Alerts page
    Then it shows no "Send test alert" button
    And sending a test alert to "pager" on the server as that user is refused with "'send-test-alert' needs the permission 'jobs:write', which this user does not have."
    And the audit log records the refused "send-test-alert" of "pager" by that user
    And the "pager" webhook has received no message

  Scenario: With no alert channel, the Alerts page shows how to add one
    When a user with "jobs:read" opens the Alerts page
    Then it says "No alert channel is configured in this app. Add one with AddAlerts:"
    And it shows the code "alerts.AddSlack(\"ops\", builder.Configuration[\"Alerts:Slack\"]!);"
    And it shows no channels table

  Scenario: An Authorize rule hides a recurring job from the Schedules page and its name from the Alerts page
    Given the security maps the role "ops" to all permissions
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    And a Slack channel "ops" and a webhook channel "pager" with fake webhooks
    And "charge-card" on the queue "billing" runs with cron "0 * * * *"
    And "sync-invoices" on the queue "default" runs with cron "*/10 * * * *"
    And "charge-card" and "sync-invoices" send their alerts to "pager"
    When a user in the role "ops" opens the Schedules page
    Then the schedules table lists "sync-invoices" only
    When they open the Alerts page
    Then "pager" alerts for "sync-invoices"
