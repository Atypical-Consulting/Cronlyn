@v1
Feature: Execution and reliability
  As an operator
  I want failed jobs to be retried predictably and duplicates prevented
  So that background work is safe in production

  Scenario: Retry with exponential backoff and jitter
    Given "sync-invoices" has a retry policy of 5 attempts with exponential backoff starting at 2 seconds and 20% jitter
    And "sync-invoices" throws an HttpRequestException on every attempt
    When "sync-invoices" is enqueued
    Then "sync-invoices" was attempted 5 times
    And the delays between attempts are 2, 4, 8 and 16 seconds, each within 20% either way
    And each attempt is recorded with its exception
    And the job state is "DeadLettered"

  Scenario: Do not retry non-retryable errors
    Given the retry policy of "sync-invoices" marks ValidationException as non-retryable
    When "sync-invoices" throws a ValidationException
    Then the job state is "DeadLettered"
    And "sync-invoices" was attempted 1 time

  Scenario: Replay a dead-lettered job
    Given "sync-invoices" is dead-lettered after 5 attempts
    When I retry "sync-invoices" through IJobScheduler
    Then a new attempt is enqueued with attempt number 6
    And "sync-invoices" has a fresh budget of 5 attempts
    And the action is recorded in the audit log

  Scenario: Replay every dead-lettered job that matches a filter
    Given these dead-lettered jobs:
      | job                   | dead-lettered at     |
      | sync-invoices         | 2026-12-04T10:00:00Z |
      | sync-invoices         | 2026-12-04T12:00:00Z |
      | send-invoice-reminder | 2026-12-04T12:10:00Z |
      | sync-invoices         | 2026-12-04T12:30:00Z |
    When I retry the dead-lettered "sync-invoices" jobs created between 11:00 and 13:00 through IJobScheduler
    Then 2 jobs are replayed with a fresh retry budget
    And the other dead-lettered jobs are left as they are
    And each replay is recorded in the audit log

  Scenario: Run a cancelled job again
    Given "import-catalog" was cancelled before it started
    When I retry "import-catalog" through IJobScheduler
    Then the call returns true
    And "import-catalog" is enqueued again
    And the action is recorded in the audit log

  Scenario: A succeeded job is not replayed in place
    Given "import-catalog" succeeded after 1 attempt
    When I retry "import-catalog" through IJobScheduler
    Then the call returns false
    And "import-catalog" is still succeeded with its result

  Scenario: Cancelling reports what it did
    Given "import-catalog" is running
    And "send-newsletter" is enqueued
    And "sync-invoices" succeeded after 1 attempt
    When I cancel each of them through IJobScheduler
    Then the results are "Requested" for "import-catalog", "Cancelled" for "send-newsletter" and "AlreadyFinished" for "sync-invoices"

  Scenario: Retrying a job that has not finished does nothing
    Given "import-catalog" is running
    When I retry "import-catalog" through IJobScheduler
    Then the call returns false
    And "import-catalog" is still running

  Scenario: Cancel the waiting jobs that match a filter
    Given 3 "send-newsletter" jobs are enqueued
    And 1 "send-invoice-reminder" job is enqueued
    When I cancel the "send-newsletter" jobs through IJobScheduler
    Then the call returns 3
    And the 3 "send-newsletter" jobs are cancelled
    And "send-invoice-reminder" is still enqueued
    And each cancellation is recorded in the audit log

  Scenario: Delete the jobs that match a filter
    Given these jobs:
      | job            | state        | created at           |
      | import-catalog | Succeeded    | 2026-12-01T10:00:00Z |
      | import-catalog | DeadLettered | 2026-12-02T10:00:00Z |
      | import-catalog | Succeeded    | 2026-12-04T10:00:00Z |
    When I delete the "import-catalog" jobs created before 2026-12-03T00:00:00Z through IJobScheduler
    Then the call returns 2
    And only the "import-catalog" job created at 2026-12-04T10:00:00Z is still stored

  Scenario: Bulk calls refuse an empty filter
    Given 3 "send-newsletter" jobs are enqueued
    When I delete the jobs that match an empty filter through IJobScheduler
    Then a CronlynException is thrown with code "CRN-INVALID-REQUEST"
    And the 3 jobs are still enqueued

  Scenario: Read jobs a page at a time, newest first
    Given 120 "import-catalog" jobs were created one second apart
    When I query the "import-catalog" jobs through IJobScheduler with a limit of 50
    Then the first page has the 50 newest jobs and a cursor
    And following the cursors returns the 120 jobs once each, newest first

  Scenario: Move a pending job and change its payload
    Given the current time is 2026-12-04T10:00:00Z
    And "send-reminder" is scheduled for 2026-12-04T15:00:00Z with the payload {"text":"Meeting at 4"}
    When I update "send-reminder" to run at 2026-12-04T16:45:00Z with the payload {"text":"Meeting at 5"} through IJobScheduler
    Then the call returns true
    And "send-reminder" is due at 2026-12-04T16:45:00Z with the payload {"text":"Meeting at 5"}
    And the action is recorded in the audit log

  Scenario: A job that has started cannot be updated
    Given "import-catalog" is running
    When I update "import-catalog" to run at 2026-12-04T16:45:00Z through IJobScheduler
    Then the call returns false

  Scenario: Wait for one job's outcome
    Given "generate-report" is enqueued and takes 10 seconds
    When I wait for "generate-report" with a timeout of 1 minute
    Then the wait returns after 10 seconds with the state "Succeeded"

  Scenario: A wait that times out returns the job as it is
    Given "generate-report" is enqueued and takes 2 minutes
    When I wait for "generate-report" with a timeout of 1 minute
    Then the wait returns after 1 minute with the state "Running"

  Scenario: A job waiting for a retry has not finished
    Given "sync-invoices" fails on its first attempt and succeeds on its second, 2 seconds later
    When I wait for "sync-invoices" with a timeout of 1 minute
    Then the wait returns with the state "Succeeded" and 2 attempts

  Scenario: Deduplicate with an idempotency key
    Given the current time is 2026-12-04T10:00:00Z
    And "charge-order" was enqueued with idempotency key "order-981"
    When "charge-order" is enqueued again with idempotency key "order-981" 23 hours later
    Then no new job is created
    And the call returns the id of the existing job

  Scenario: Debounce on an idempotency key
    Given the current time is 2026-12-04T10:00:00Z
    And "reindex-document" was scheduled in 30 seconds with payload { "version": 1 } and debounce key "doc-42"
    When "reindex-document" is scheduled in 30 seconds with payload { "version": 2 } and debounce key "doc-42", 10 seconds later
    Then no new job is created
    And the call returns the id of the existing job
    When the clock advances to 2026-12-04T10:00:39Z
    Then "reindex-document" has not run
    When the clock advances to 2026-12-04T10:00:40Z
    Then "reindex-document" has run 1 time, with payload { "version": 2 }

  Scenario: Debounce without an idempotency key is refused
    When I enqueue "reindex-document" with Debounce and no idempotency key
    Then a CronlynException is thrown with code "CRN-INVALID-REQUEST"

  Scenario: Debounce creates a new job once the existing one has started
    Given "reindex-document" is running with payload { "version": 1 } and debounce key "doc-42"
    When "reindex-document" is scheduled in 30 seconds with payload { "version": 2 } and debounce key "doc-42", 10 seconds later
    Then the call returns a new job, due in 30 seconds with payload { "version": 2 }

  Scenario: Enforce an execution timeout
    Given "generate-pdf" has a timeout of 30 seconds
    When an execution of "generate-pdf" is still running after 30 seconds
    Then its CancellationToken is cancelled
    And the attempt is recorded as "TimedOut"

  Scenario: Cancel a running job
    Given "import-catalog" is running
    When I cancel "import-catalog" through IJobScheduler
    Then the job's CancellationToken is signalled within 1 second
    And the job state is "Cancelled"

  Scenario: Graceful shutdown
    Given the host shutdown timeout is 30 seconds
    And 2 jobs are running, one needing 10 more seconds and one needing 60 more seconds
    When the host receives a shutdown signal
    Then no new job is picked up
    And the job needing 10 more seconds ends in state "Succeeded"
    And the job needing 60 more seconds has its CancellationToken signalled after 30 seconds
    And that job is released for another node without counting as a failed attempt

  Scenario: Limit concurrency per job type
    Given 3 nodes are running
    And "generate-pdf" has a max concurrency of 2
    When 10 "generate-pdf" jobs are enqueued
    Then no more than 2 run at the same time across all nodes

  Scenario: Limit concurrency per key
    Given "sync-customer" has a max concurrency of 1 per key "customerId"
    When 2 jobs for customer 42 and 1 job for customer 7 are enqueued
    Then the jobs for customer 42 run one after the other
    And the job for customer 7 runs in parallel with them

  Scenario: Limit executions per time window
    Given the current time is 2026-12-04T10:00:00Z
    And "send-sms" is limited to 2 executions per minute
    When "send-sms" is enqueued 3 times
    Then "send-sms" has run 2 times
    And one "send-sms" job waits until 2026-12-04T10:01:00Z, with a throttled attempt that does not count toward retries
    When the clock advances to 2026-12-04T10:01:00Z
    Then "send-sms" has run 3 times

  Scenario: Limit executions per time window and per key
    Given the current time is 2026-12-04T10:00:00Z
    And "sync-customer" is limited to 1 execution per minute per customer
    When "sync-customer" is enqueued for customers 42, 42 and 7
    Then "sync-customer" has run 2 times, for customers 42 and 7
    And one "sync-customer" job waits until 2026-12-04T10:01:00Z, with a throttled attempt that does not count toward retries

  Scenario: Skip a cron occurrence while the previous run is still running
    Given "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has the overlap policy "Skip"
    And the 10:00 run is still running at 11:00
    When the 11:00 occurrence is due
    Then the occurrence is recorded as "Skipped"
    And no second run starts

  Scenario: Process high-priority queues first
    Given the queues are declared in the order "critical", "default"
    And queues "critical" and "default" both have pending jobs
    When a worker is free
    Then it takes the next job from "critical" first

  Scenario: Pause and resume a queue
    Given "send-newsletter" runs on the queue "emails"
    When I pause the queue "emails"
    And "send-newsletter" is enqueued 2 times
    Then "send-newsletter" has not run
    And the queue "emails" is paused
    And the action is recorded in the audit log
    When I resume the queue "emails"
    Then "send-newsletter" has run 2 times

  Scenario: Pause a queue with a reason
    Given the current time is 2026-12-04T10:00:00Z
    When "alice@example.com" pauses the queue "emails" with the reason "Mail provider outage, INC-4521"
    Then the queues list "emails" as paused by "alice@example.com" at 2026-12-04T10:00:00Z with the reason "Mail provider outage, INC-4521"
    And the audit log records the reason with the pause
    When I resume the queue "emails"
    Then the queues list "emails" as not paused, with no reason

  @v2
  Scenario: Share the workers fairly between tenants
    Given one worker
    And tenant "acme" has 4 "build-report" jobs waiting, all due before the 2 of tenant "globex"
    When the worker runs every waiting job
    Then the jobs run for the tenants "acme", "globex", "acme", "globex", "acme", "acme" in this order

  Scenario: Expire a job that waited too long in the queue
    Given "send-otp" has a time-to-live of 5 minutes
    And every worker is busy
    When "send-otp" is enqueued
    And the clock advances by 5 minutes
    Then the job state is "Expired"
    And "send-otp" has not run

  Scenario: Never run a recurring job twice for the same occurrence
    Given 3 nodes are running
    And "nightly-report" runs with cron "0 2 * * *" on every node
    When the 02:00 occurrence is due
    Then exactly one execution is created for that occurrence

  Scenario: Run middleware around every execution
    Given a middleware is registered for all jobs
    When a job runs
    Then the middleware runs before and after the job, with the job context

  Scenario: Skip an execution from a middleware
    Given a middleware that does not call next is registered for all jobs
    When a job is enqueued
    Then the job does not run
    And the job state is "Skipped"

  Scenario: An outcome is recorded after the storage comes back
    Given the storage fails every attempt to record a job's outcome
    When "import-catalog" runs and succeeds during the outage
    And 10 seconds pass on the node's clock
    Then "import-catalog" is still running in the storage, and its node keeps trying to record the outcome
    When the storage comes back
    Then "import-catalog" is recorded as succeeded within 30 seconds

  Scenario: Retry after a list of delays, the last one repeating
    Given "sync-invoices" has a retry policy of 5 attempts with the delays 1 minute, 5 minutes and 30 minutes
    And "sync-invoices" throws an HttpRequestException on every attempt
    When "sync-invoices" is enqueued
    Then "sync-invoices" was attempted 5 times
    And the delays between attempts are exactly 60, 300, 1800 and 1800 seconds
    And the job state is "DeadLettered"

  Scenario Outline: A list of delays is refused when it cannot be used
    When the code creates a retry policy of <attempts> attempts with the delays <delays>
    Then the call throws an ArgumentOutOfRangeException naming "<parameter>"

    Examples:
      | attempts | delays    | parameter |
      | 0        | 1 minute  | attempts  |
      | 3        | none      | delays    |
      | 3        | -1 second | delays    |

  Scenario: Resolve the retry policy at each failure
    Given the current time is 2026-12-04T10:00:00Z
    And a retry policy provider answers 3 attempts with the delays 10 minutes for "run-pipeline"
    And "run-pipeline" throws an HttpRequestException on every attempt
    When "run-pipeline" is enqueued
    Then its next attempt is due at 2026-12-04T10:10:00Z
    When the provider now answers 3 attempts with the delays 2 minutes for "run-pipeline"
    And the clock advances to 2026-12-04T10:10:00Z
    Then its next attempt is due at 2026-12-04T10:12:00Z
    When the clock advances to 2026-12-04T10:12:00Z
    Then "run-pipeline" was attempted 3 times
    And the job state is "DeadLettered"

  Scenario: A new attempt budget from the provider applies to the same execution
    Given the current time is 2026-12-04T10:00:00Z
    And a retry policy provider answers 5 attempts with the delays 10 minutes for "run-pipeline"
    And "run-pipeline" throws an HttpRequestException on every attempt
    When "run-pipeline" is enqueued
    Then its next attempt is due at 2026-12-04T10:10:00Z
    When the provider now answers 2 attempts with the delays 10 minutes for "run-pipeline"
    And the clock advances to 2026-12-04T10:10:00Z
    Then "run-pipeline" was attempted 2 times
    And the job state is "DeadLettered"

  Scenario: The job's own policy applies when the provider has no answer
    Given "sync-invoices" has a retry policy of 2 attempts with the delays 30 seconds
    And a retry policy provider answers nothing for "sync-invoices"
    And "sync-invoices" throws an HttpRequestException on every attempt
    When "sync-invoices" is enqueued
    Then "sync-invoices" was attempted 2 times
    And the delays between attempts are exactly 30 seconds

  Scenario: A provider that fails leaves the job's own policy in charge
    Given "sync-invoices" has a retry policy of 2 attempts with the delays 30 seconds
    And the retry policy provider throws an InvalidOperationException for "sync-invoices"
    And "sync-invoices" throws an HttpRequestException on every attempt
    When "sync-invoices" is enqueued
    Then "sync-invoices" was attempted 2 times
    And the delays between attempts are exactly 30 seconds
    And the warning "RetryPolicyProviderFailed" was logged with the job name "sync-invoices"

  Scenario: The provider is told which attempt failed and why
    Given a retry policy provider records what it is asked for "sync-invoices" and answers 3 attempts with the delays 1 second
    And "sync-invoices" throws an HttpRequestException on every attempt
    When "sync-invoices" is enqueued
    Then the provider was asked 3 times, for the attempts 1, 2 and 3, each with an HttpRequestException
