@v1
Feature: Observability
  As an operator
  I want traces, metrics and logs out of the box
  So that I can monitor jobs in my existing tools

  Scenario: Link a job trace to the request that enqueued it
    Given a job is enqueued while the current trace id is "4bf92f3577b34da6a3ce929d0e0e4736"
    When the job runs later on another node
    Then the job span has a link to trace "4bf92f3577b34da6a3ce929d0e0e4736"
    And the job span is named "traced-job", with "cronlyn.job.attempt" 1 and "cronlyn.job.outcome" "Succeeded"

  Scenario: Publish standard metrics
    When jobs run
    Then the meter "Cronlyn" publishes "cronlyn.jobs.executed", "cronlyn.jobs.failed", "cronlyn.jobs.duration" and "cronlyn.queue.depth"
    And each metric is tagged with the job name and the queue

  Scenario: Expose health checks
    Given Cronlyn health checks are registered
    When the storage provider is unreachable
    Then the "cronlyn-storage" health check reports "Unhealthy"

  Scenario: Report a job that has not succeeded within its window
    Given the current time is 2026-12-04T01:00:00Z
    And "nightly-report" runs with cron "0 2 * * *"
    And "nightly-report" must succeed within 25 hours
    And "nightly-report" throws an HttpRequestException on every attempt
    And Cronlyn health checks are registered
    When the clock advances to 2026-12-05T02:30:00Z
    Then the "cronlyn-job:nightly-report" health check reports "Unhealthy"

  Scenario: Report a job that keeps succeeding within its window as healthy
    Given the current time is 2026-12-04T01:00:00Z
    And "nightly-report" runs with cron "0 2 * * *"
    And "nightly-report" must succeed within 25 hours
    And Cronlyn health checks are registered
    When the clock advances to 2026-12-06T02:30:00Z
    Then the "cronlyn-job:nightly-report" health check reports "Healthy"

  Scenario: Report a missed occurrence as degraded
    Given "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" must succeed within 3 hours
    And Cronlyn health checks are registered
    And the 10:00 run is still running at 11:00
    When the 11:00 occurrence is due
    Then the "cronlyn-job:hourly-sync" health check reports "Degraded"

  Scenario: A job whose recurring jobs have all ended is not judged on its window
    Given the current time is 2026-12-04T01:00:00Z
    And "nightly-report" must succeed within 25 hours
    And "nightly-report" runs with cron "0 2 * * *" until 2026-12-05T02:00:00Z
    And Cronlyn health checks are registered
    When the clock advances to 2026-12-08T02:30:00Z
    Then the "cronlyn-job:nightly-report" health check reports "Healthy"
    And the scheduler health lists no "NoRecentSuccess" item for "nightly-report"

  Scenario: The window of a job starts when its first recurring job was created
    Given the current time is 2026-12-04T01:00:00Z
    And "sync-customer" must succeed within 25 hours
    And "sync-customer" throws an HttpRequestException on every attempt
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 2 * * *"
    And Cronlyn health checks are registered
    When the clock advances to 2026-12-05T02:30:00Z
    Then the "cronlyn-job:sync-customer" health check reports "Unhealthy"
    And the scheduler health lists a "NoRecentSuccess" item for "sync-customer"

  Scenario: The job health check names the recurring job whose occurrence did not run
    Given the current time is 2026-12-04T05:00:00Z
    And the calendar "maintenance" blocks 2026-12-04
    And "sync-customer" must succeed within 3 hours
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    And the recurring job "sync-customer-43" runs "sync-customer" with the schedule { "cron": "0 6 * * *", "skipOn": "maintenance" }
    And Cronlyn health checks are registered
    When the clock advances to 2026-12-04T06:30:00Z
    Then the "cronlyn-job:sync-customer" health check reports "Degraded", naming "sync-customer-43"

  Scenario: Health lists each paused recurring job of a job type, with its reason
    Given the current time is 2026-12-04T05:00:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    And the recurring job "sync-customer-43" runs "sync-customer" with cron "0 6 * * *"
    And the recurring job "sync-customer-43" is paused with the reason "Customer offboarding"
    When the clock advances to 2026-12-04T06:30:00Z
    Then the scheduler health lists a "Paused" item for "sync-customer-43" saying "Customer offboarding"
    And the scheduler health lists no "Paused" item for "sync-customer-42"

  Scenario: Structured logs per execution
    When a job logs through ILogger
    Then each log entry includes the job id, job name and attempt number

  Scenario: Keep secrets out of a failed job's span and Cronlyn's logs
    Given "sync-invoices" throws an exception whose message holds a connection string with a password
    When "sync-invoices" runs and fails
    Then its span's status and exception event replace the password with "[REDACTED]"
    And Cronlyn's log of the failure replaces the password with "[REDACTED]"

  Scenario: Measure how late each attempt starts
    Given the current time is 2026-12-04T10:00:00Z
    And each node runs at most 1 job at a time
    And "generate-pdf" takes 3 seconds to run
    When 2 executions of "generate-pdf" are enqueued at 10:00:00
    Then the histogram "cronlyn.jobs.start_delay" records 0 and 3 seconds for "generate-pdf"
    And each measurement is tagged with the job name and the queue

  Scenario: Report how long the oldest waiting job has been due
    Given the current time is 2026-12-04T10:00:00Z
    And the queue "emails" is paused
    And "send-email" is enqueued in the queue "emails"
    When the clock advances to 2026-12-04T10:05:00Z
    Then the gauge "cronlyn.queue.oldest_due_age" reports 300 seconds for "send-email" in the queue "emails"
    And the gauge "cronlyn.queue.depth" reports 1 for "send-email" in the queue "emails"

  Scenario: Count running jobs and missed occurrences
    Given "hourly-sync" runs with cron "0 * * * *"
    And no node was up from 2026-12-04T10:05:00Z to 2026-12-04T13:05:00Z
    When a node starts at 2026-12-04T13:05:00Z
    Then the counter "cronlyn.jobs.misfired" has counted 2 for "hourly-sync"
    And while its catch-up run executes, the up-down counter "cronlyn.jobs.running" reports 1 for "hourly-sync"

  Scenario: Count every missed occurrence when RunOnce runs the on-time one
    Given "hourly-sync" runs with cron "0 * * * *"
    And no node was up from 2026-12-04T10:05:00Z to 2026-12-04T13:00:30Z
    When a node starts at 2026-12-04T13:00:30Z
    Then the counter "cronlyn.jobs.misfired" has counted 2 for "hourly-sync"

  Scenario: Time every storage call, and trace those made inside a trace
    Given a request span is current
    When "send-welcome-email" is enqueued and runs
    Then the histogram "cronlyn.storage.duration" has measurements tagged "cronlyn.storage.operation" = "enqueue", "acquire_batch" and "complete_attempt"
    And the request span has a child span "cronlyn.storage.enqueue"
    And the job's execution span has a child span "cronlyn.storage.complete_attempt"
    And the polling loop, which runs outside any trace, starts no span
