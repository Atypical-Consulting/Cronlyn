@v1
Feature: Throughput
  As an operator watching the dashboard
  I want to know how many executions finished per minute, hour and day, by final state
  So that I see a failure spike or a stall without a metrics backend

  # In-memory storage, FakeTimeProvider. A node writes its counts at its next engine cycle (every second of FakeTimeProvider time).
  # "read at <time>" advances the clock to that time, then calls IJobScheduler.GetThroughputAsync. A time without a date is on the
  # scenario's current day, UTC.

  Scenario: Count the executions that finished in each minute, by final state
    Given the current time is 2026-12-05T13:38:00Z
    And 3 executions of "import-order" succeed at 13:39:10
    And 1 execution of "import-order" is dead-lettered at 13:39:40
    And 2 executions of "import-order" succeed at 13:40:05
    When the throughput of the last hour is read at 13:40:30
    Then it has 60 buckets of 1 minute, the first starting at 2026-12-05T12:41:00Z and the last at 2026-12-05T13:40:00Z
    And the 13:39 bucket has 3 Succeeded and 1 DeadLettered
    And the 13:40 bucket has 2 Succeeded and 0 DeadLettered
    And every other bucket has 0 executions

  Scenario: Count skipped, expired and cancelled executions apart
    Given the current time is 2026-12-05T13:38:30Z
    And the queue "mail" is paused
    And "send-otp" has a time-to-live of 1 minute
    And "send-otp" is enqueued in the queue "mail" at 13:38:30
    And a middleware skips "sync-stock", which runs at 13:39:05
    And "rebuild-index" is scheduled for 14:00 and cancelled at 13:39:30
    When the throughput of the last hour is read at 13:40:30
    Then the 13:39 bucket has 1 Skipped, 1 Expired and 1 Cancelled

  Scenario: A cron occurrence skipped for an overlap counts as Skipped when it is created
    Given the current time is 2026-12-05T13:37:30Z
    And "minute-sync" runs with cron "* * * * *"
    And "minute-sync" has the overlap policy "Skip"
    And the 13:38 run of "minute-sync" needs until 13:40:20
    When the throughput of the last hour is read at 13:40:30
    Then the 13:38 bucket has 0 executions
    And the 13:39 bucket has 1 Skipped
    And the 13:40 bucket has 1 Succeeded and 1 Skipped

  Scenario: A waiting occurrence cancelled by the overlap policy CancelPrevious counts as Cancelled
    Given the current time is 2026-12-05T13:37:30Z
    And "minute-sync" runs with cron "* * * * *"
    And "minute-sync" has the overlap policy "CancelPrevious"
    And no worker is free
    When the throughput of the last hour is read at 13:40:30
    Then the 13:38 bucket has 0 executions
    And the 13:39 bucket has 1 Cancelled
    And the 13:40 bucket has 1 Cancelled

  Scenario: A failed attempt with a retry left is not counted, its final outcome is
    Given the current time is 2026-12-05T13:38:00Z
    And "import-order" fails its first attempt at 13:39:10 and succeeds on its retry at 13:40:10
    When the throughput of the last hour is read at 13:40:30
    Then the 13:39 bucket has 0 executions
    And the 13:40 bucket has 1 Succeeded

  Scenario: A replayed execution counts again when it finishes again
    Given the current time is 2026-12-05T13:38:00Z
    And 1 execution of "import-order" is dead-lettered at 13:39:40
    And it is replayed at 13:40:00 and succeeds at 13:40:05
    When the throughput of the last hour is read at 13:40:30
    Then the 13:39 bucket has 1 DeadLettered
    And the 13:40 bucket has 1 Succeeded and 0 DeadLettered

  Scenario: The counts of several nodes add up
    Given the current time is 2026-12-05T13:38:00Z
    And 3 nodes are running
    And each node runs 4 executions of "import-order" that succeed at 13:39:10
    When the throughput of the last hour is read at 13:40:30
    Then the 13:39 bucket has 12 Succeeded

  Scenario: A read shows the counts written since the previous read
    Given the current time is 2026-12-05T13:38:00Z
    And 1 execution of "import-order" succeeds at 13:39:10
    And the throughput of the last hour is read at 13:39:30
    And 2 executions of "import-order" succeed at 13:39:40
    When the throughput of the last hour is read at 13:40:30
    Then the 13:39 bucket has 3 Succeeded

  Scenario: Read the last day per hour
    Given the current time is 2026-12-05T09:00:00Z
    And 5 executions of "import-order" succeed at 09:15:00
    And 2 executions of "import-order" succeed at 13:39:00
    When the throughput of the last day is read at 13:40:30
    Then it has 24 buckets of 1 hour, the first starting at 2026-12-04T14:00:00Z and the last at 2026-12-05T13:00:00Z
    And the 2026-12-05T09:00:00Z bucket has 5 Succeeded
    And the 2026-12-05T13:00:00Z bucket has 2 Succeeded
    And no bucket has a Running value

  Scenario: Read the last week per UTC day
    Given the current time is 2026-11-29T10:00:00Z
    And 4 executions of "import-order" succeed at 2026-11-29T10:00:05Z
    And 1 execution of "import-order" is dead-lettered at 2026-12-04T23:59:59Z
    And 2 executions of "import-order" succeed at 2026-12-05T00:00:01Z
    When the throughput of the last week is read at 2026-12-05T13:40:30Z
    Then it has 7 buckets of 1 day, the first starting at 2026-11-29T00:00:00Z and the last at 2026-12-05T00:00:00Z
    And the 2026-11-29T00:00:00Z bucket has 4 Succeeded
    And the 2026-12-04T00:00:00Z bucket has 1 DeadLettered
    And the 2026-12-05T00:00:00Z bucket has 2 Succeeded
    And no bucket has a Running value

  Scenario: Sample the running executions once a minute, across nodes
    Given the current time is 2026-12-05T13:38:30Z
    And 2 nodes are running
    And the first node runs 3 executions of "import-order" and the second node 2, from 13:38:40 until 13:40:20
    When the throughput of the last hour is read at 13:40:30
    Then the 13:38 bucket has 0 Running
    And the 13:39 bucket has 5 Running
    And the 13:40 bucket has 5 Running and 5 Succeeded

  Scenario: Minute counts are kept 2 hours, hour counts 2 days and day counts 8 days
    Given the current time is 2026-12-05T13:38:00Z
    And 1 execution of "import-order" succeeds at 13:39:10
    When the clock advances to 2026-12-05T13:39:12Z
    Then the node has added 1 to the counter "cronlyn:throughput:m:202612051339:Succeeded" with the expiry 2026-12-05T15:39:00Z
    And the node has added 1 to the counter "cronlyn:throughput:h:2026120513:Succeeded" with the expiry 2026-12-07T13:00:00Z
    And the node has added 1 to the counter "cronlyn:throughput:d:20261205:Succeeded" with the expiry 2026-12-13T00:00:00Z

  Scenario: A count the storage refuses is dropped and never affects the job
    Given the current time is 2026-12-05T13:38:00Z
    And the storage refuses every counter write
    And 1 execution of "import-order" succeeds at 13:39:10
    When the clock advances to 2026-12-05T13:39:12Z
    Then the job state is "Succeeded"
    And Cronlyn logs the warning "ThroughputCountsDropped" once, with the count 1
    When the storage accepts counter writes again
    And the throughput of the last hour is read at 13:40:30
    Then the 13:39 bucket has 0 Succeeded

  Scenario: The throughput cannot be read over HTTP
    Given a worker application with the HTTP API, exposing "generate-pdf"
    And a client application configured with AddCronlynClient and UseApi, holding an API key with "jobs:read"
    When the client reads the throughput of the last hour with IJobScheduler
    Then it throws a NotSupportedException with the message "GetThroughputAsync is not available over HTTP (cronlyn.UseApi): call it on a node, or in an application that uses the storage."
