@v1
Feature: Lifecycle hooks
  As a developer
  I want to act when a job is created and to be told when its state changes
  So that I can carry context such as a correlation id and react to failures without polling the storage

  Scenario: Capture context at enqueue time and read it back when the job runs
    Given an enqueue filter that copies the current correlation id into the tag "correlation"
    And a middleware that reads the tag "correlation" from the job context
    When "send-welcome-email" is enqueued while the current correlation id is "req-7f3a"
    Then the stored job carries the tag "correlation" = "req-7f3a"
    And the middleware reads "req-7f3a" when the job runs

  Scenario: Set the tenant from an enqueue filter
    Given an enqueue filter that sets the tenant from the current request's tenant
    When "send-otp" is enqueued during a request for tenant "acme"
    Then the stored job's tenant is "acme"

  Scenario: An enqueue filter also runs for a call that an idempotency key deduplicates
    Given an enqueue filter that counts its calls
    And "charge-order" was enqueued with idempotency key "order-981"
    When "charge-order" is enqueued again with idempotency key "order-981"
    Then no new job is created
    And the enqueue filter was called 2 times

  Scenario: Refuse an invalid tag from an enqueue filter
    Given an enqueue filter that sets the tag "order:id" = "981"
    When "charge-order" is enqueued
    Then the call throws a CronlynException with code "CRN-INVALID-REQUEST" whose message names the tag "order:id"
    And no job of "charge-order" is stored

  Scenario: Veto a job at enqueue time
    Given an enqueue filter that throws an InvalidOperationException "tenant acme is suspended" for "charge-order"
    When "charge-order" is enqueued
    Then the call throws an InvalidOperationException "tenant acme is suspended"
    And no job of "charge-order" is stored

  Scenario: A vetoed recurring occurrence is recorded as skipped
    Given the current time is 2026-12-04T09:59:30Z
    And "hourly-sync" runs with cron "0 * * * *"
    And an enqueue filter that throws an InvalidOperationException "maintenance window" for "hourly-sync"
    When the clock advances to 2026-12-04T10:00:00Z
    Then "hourly-sync" has exactly 1 execution for the 10:00 occurrence
    And that execution is "Skipped" with "cronlyn.skip_reason" = "vetoed: maintenance window" in its metadata

  Scenario: Notify the state changes of a job that succeeds
    Given an event handler is registered
    When "send-welcome-email" is enqueued
    Then the event handler receives, in this order: "Started", "Succeeded"
    And both events carry the job id, the job name "send-welcome-email", the queue "default" and attempt 1

  Scenario: Notify every failed attempt of a job, then its dead letter
    Given an event handler is registered
    And the current time is 2026-12-04T10:00:00Z
    And "sync-invoices" has a retry policy of 2 attempts with exponential backoff starting at 2 seconds and 0% jitter
    And "sync-invoices" throws an HttpRequestException on every attempt
    When "sync-invoices" is enqueued
    Then the event handler receives, in this order: "Started", "RetryScheduled", "Started", "DeadLettered"
    And the "RetryScheduled" event carries attempt 1, the outcome "Failed", the exception type "System.Net.Http.HttpRequestException" and the next attempt at 2026-12-04T10:00:02Z
    And the "DeadLettered" event carries attempt 2, the outcome "Failed", the exception type "System.Net.Http.HttpRequestException" and no next attempt

  Scenario: Tell a timed-out attempt from a failed one
    Given an event handler is registered
    And "generate-pdf" has a timeout of 30 seconds and a retry policy of 1 attempt
    When an execution of "generate-pdf" is still running after 30 seconds
    Then the event handler receives "DeadLettered" with attempt 1 and the outcome "TimedOut"

  Scenario: Redact secrets in an event's exception message
    Given an event handler is registered
    And "sync-invoices" throws an exception whose message holds a connection string with a password
    And "sync-invoices" has a retry policy of 1 attempt
    When "sync-invoices" is enqueued
    Then the "DeadLettered" event's exception message replaces the password with "[REDACTED]"

  Scenario: Notify a job cancelled before it started
    Given an event handler is registered
    And "import-catalog" is scheduled in 1 hour
    When I cancel "import-catalog" through IJobScheduler
    Then the event handler receives exactly one event, "Cancelled", with attempt 0

  Scenario: Notify a running job's cancellation
    Given an event handler is registered
    And "import-catalog" is running
    When I cancel "import-catalog" through IJobScheduler
    Then the event handler receives, in this order: "Started", "Cancelled"
    And the "Cancelled" event carries attempt 1 and the outcome "Cancelled"

  Scenario: Notify an expired job
    Given an event handler is registered
    And the queue "emails" is paused
    And "send-otp" is enqueued in the queue "emails" with a time-to-live of 5 minutes
    When the clock advances by 5 minutes
    Then the event handler receives exactly one event, "Expired", for "send-otp"

  Scenario: Notify an execution skipped by a middleware
    Given an event handler is registered
    And a middleware that does not call next is registered for all jobs
    When a job is enqueued
    Then the event handler receives, in this order: "Started", "Skipped"
    And the "Skipped" event carries the outcome "Skipped"

  Scenario: Raise an event only once the storage has recorded the change
    Given an event handler is registered
    And the storage fails every attempt to record a job's outcome
    When "import-catalog" runs and succeeds during the outage
    Then the event handler has received "Started" but not "Succeeded" for "import-catalog"
    When the storage comes back
    Then the event handler receives "Succeeded" for "import-catalog" exactly once

  Scenario: A failing handler changes nothing for the job or the other handlers
    Given two event handlers are registered, the first throwing on every event
    When "send-welcome-email" is enqueued
    Then the job state is "Succeeded"
    And the second handler receives, in this order: "Started", "Succeeded"
    And Cronlyn logs the warning "JobEventHandlerFailed" 2 times, naming the first handler

  Scenario: Each event is handled in its own DI scope
    Given an event handler that records the instance of a scoped service it receives
    When "send-welcome-email" is enqueued
    Then the handler saw 2 different instances of the scoped service

  Scenario: Drop events past 10000 waiting, and say so
    Given an event handler that blocks on the first event it receives until the test releases it
    When jobs of "send-welcome-email" run until 10003 more events have been raised
    Then 10000 events wait for the handler and 3 are dropped
    And Cronlyn logs the warning "JobEventsDropped" once, with the count 3
    And every job of "send-welcome-email" is "Succeeded"

  Scenario: Wait for the event handlers in tests
    Given an event handler that yields the thread for 100 milliseconds before recording each event
    When "send-welcome-email" is enqueued
    And I call WaitUntilIdleAsync
    Then the event handler has already recorded 2 events
