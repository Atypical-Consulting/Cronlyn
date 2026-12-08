@v1
Feature: Scheduling
  As a developer
  I want to run jobs now, later, on a cron schedule or on demand
  So that every timing need is covered by one API

  Scenario: Enqueue a job for immediate execution
    Given the scheduler is running
    When I enqueue "send-welcome-email" with payload { "userId": 42 }
    Then the enqueue call returns a job id
    And "send-welcome-email" has run 1 time

  Scenario: Schedule a job that takes no payload for later
    Given the current time is 2026-12-04T10:00:00Z
    And "cleanup" takes no payload
    When I schedule "cleanup" without a payload to run in 2 hours
    Then the job state is "Scheduled"
    When the clock advances to 2026-12-04T12:00:00Z
    Then "cleanup" has run 1 time

  Scenario: Schedule a delayed job
    Given the current time is 2026-12-04T10:00:00Z
    When I schedule "send-reminder" to run in 2 hours
    Then the job state is "Scheduled"
    When the clock advances to 2026-12-04T11:59:59Z
    Then "send-reminder" has not run
    When the clock advances to 2026-12-04T12:00:00Z
    Then "send-reminder" has run 1 time

  Scenario: Register a recurring cron job
    Given the current time is 2026-12-04T10:00:00Z
    When I register "nightly-report" with cron "0 2 * * *" in time zone "Europe/Brussels"
    Then the next 3 occurrences of "nightly-report" are 2026-12-05T02:00:00+01:00, 2026-12-06T02:00:00+01:00 and 2026-12-07T02:00:00+01:00

  Scenario: Seconds-level cron expressions
    Given the current time is 2026-12-04T10:00:00Z
    When I register "heartbeat" with cron "*/30 * * * * *"
    Then the next 3 occurrences of "heartbeat" are 2026-12-04T10:00:30Z, 2026-12-04T10:01:00Z and 2026-12-04T10:01:30Z

  Scenario: Shift a run out of the missing hour when clocks go forward
    Given "nightly-report" runs with cron "30 2 * * *" in time zone "Europe/Brussels"
    When clocks go forward on 2027-03-28
    Then "nightly-report" runs exactly once that day, at 03:00 local time

  Scenario: Avoid a double run when clocks go back
    Given "nightly-report" runs with cron "30 2 * * *" in time zone "Europe/Brussels"
    When clocks go back on 2026-10-25
    Then "nightly-report" runs exactly once that day, at the first 02:30 local time

  Scenario: Interval schedules run in both offsets when clocks go back
    Given "quarter-sync" runs with cron "*/15 * * * *" in time zone "Europe/Brussels"
    When clocks go back on 2026-10-25
    Then "quarter-sync" runs 8 times during the repeated hour from 02:00 to 03:00 local time

  Scenario Outline: An interval that does not divide its minute, hour or day becomes a fixed interval
    Given no IChatClient is configured
    When I parse the schedule "<phrase>"
    Then the result is the interval "<interval>" with no cron

    Examples:
      | phrase           | interval   |
      | every 45 minutes | 00:45:00   |
      | every 90 minutes | 01:30:00   |
      | every 7 seconds  | 00:00:07   |
      | every 5 hours    | 05:00:00   |
      | every 24 hours   | 1.00:00:00 |

  Scenario Outline: Misfire policy after downtime
    Given "hourly-sync" runs with cron "0 * * * *"
    And the application was down from 10:05 to 13:05
    And the misfire policy is "<policy>"
    When the application restarts
    Then <runs> catch-up executions are created

    Examples:
      | policy  | runs |
      | Skip    | 0    |
      | RunOnce | 1    |
      | RunAll  | 3    |

  Scenario Outline: An occurrence is misfired only when it is more than 1 minute late
    Given "hourly-sync" runs with cron "0 * * * *"
    And the application was down from 10:59:00 to <restart>
    And the misfire policy is "Skip"
    When the application restarts
    Then <runs> executions are created for the 11:00 occurrence

    Examples:
      | restart  | runs |
      | 11:01:00 | 1    |
      | 11:01:01 | 0    |

  Scenario Outline: The misfire threshold can be set for the whole application
    Given "hourly-sync" runs with cron "0 * * * *"
    And the misfire threshold is 5 minutes
    And the application was down from 10:59:00 to <restart>
    And the misfire policy is "Skip"
    When the application restarts
    Then <runs> executions are created for the 11:00 occurrence

    Examples:
      | restart  | runs |
      | 11:05:00 | 1    |
      | 11:05:01 | 0    |

  Scenario: Allow overlapping runs
    Given "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has the overlap policy "Allow"
    And the 10:00 run is still running at 11:00
    When the 11:00 occurrence is due
    Then the 11:00 occurrence starts at 11:00 while the 10:00 run is still running

  Scenario: Buffer one occurrence while the previous run is still running
    Given "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has the overlap policy "BufferOne"
    And the 10:00 run needs until 12:30
    When the clock advances to 2026-12-04T13:00:00Z
    Then the 11:00 occurrence started at 12:30
    And the 12:00 occurrence is recorded as "Skipped"

  Scenario: Cancel the previous run when the next occurrence is due
    Given "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has the overlap policy "CancelPrevious"
    And the 10:00 run is still running at 11:00 and stops when it is cancelled
    When the 11:00 occurrence is due
    Then the 10:00 execution is "Cancelled"
    And the 11:00 occurrence starts at 11:00, once the 10:00 run has stopped

  Scenario: Catch-up runs of a BufferOne recurring job run one at a time
    Given "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has the overlap policy "BufferOne"
    And the misfire policy is "RunAll"
    And each run of "hourly-sync" needs 20 minutes
    And the application was down from 10:05 to 13:05
    When the application restarts
    And the clock advances to 2026-12-04T13:59:00Z
    Then the 11:00, 12:00 and 13:00 occurrences of "hourly-sync" started at 13:05, 13:25 and 13:45
    And at most 1 run of "hourly-sync" was running at any time

  Scenario Outline: A crashed run requeued next to the waiting one does not run alongside it
    Given 2 nodes are running
    And "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has the overlap policy "<policy>"
    And the 10:00 run was requeued after its node died, while the 11:00 occurrence is waiting
    When both nodes claim jobs at the same time
    Then exactly 1 execution of "hourly-sync" is "Running"

    Examples:
      | policy         |
      | BufferOne      |
      | CancelPrevious |

  Scenario: Skip sees a run on another node
    Given 2 nodes are running
    And "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has the overlap policy "Skip"
    And the 10:00 run is still running at 11:00 on the other node
    When the 11:00 occurrence is due
    Then the 11:00 occurrence is recorded as "Skipped"

  Scenario: A manual trigger runs whatever the overlap policy
    Given "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" has the overlap policy "BufferOne"
    And the 10:00 run is still running at 10:30
    When I trigger "hourly-sync" at 10:30
    Then the triggered execution starts at 10:30 while the 10:00 run is still running

  Scenario: A node polls the storage and heartbeats every second
    Given the current time is 2026-12-04T10:00:00Z
    And "send-reminder" is stored by another application to run at 2026-12-04T10:00:03Z
    And the scheduler is running
    When 4 seconds pass, one at a time, with nothing waking the node
    Then the node's heartbeat was refreshed at every second
    And "send-reminder" started at 2026-12-04T10:00:03Z

  Scenario: Pause and resume a recurring job
    Given the current time is 2026-12-04T10:00:00Z
    And "nightly-report" runs with cron "0 2 * * *"
    When I pause "nightly-report"
    And the clock advances by 2 days
    Then "nightly-report" has not run
    When I resume "nightly-report"
    And the clock advances by 1 day
    Then "nightly-report" has run 1 time

  Scenario: Pause a recurring job with a reason
    Given "nightly-report" runs with cron "0 2 * * *"
    When I pause "nightly-report" with the reason "Waiting for the schema migration"
    Then the recurring job "nightly-report" is paused with the reason "Waiting for the schema migration"
    And the diagnosis of "nightly-report" says it is paused, with that reason
    When I resume "nightly-report"
    Then the recurring job "nightly-report" has no pause reason

  Scenario: A pause reason is at most 500 characters
    Given "nightly-report" runs with cron "0 2 * * *"
    When I pause "nightly-report" with a reason of 501 characters
    Then a CronlynException is thrown with code "CRN-INVALID-REQUEST"
    And "nightly-report" is not paused

  Scenario: Backfill a past range
    Given the current time is 2026-12-04T10:00:00Z
    And "hourly-sync" runs with cron "0 * * * *"
    And "hourly-sync" already has an execution for the occurrence of 2026-12-04T07:00:00Z
    When I backfill "hourly-sync" from 2026-12-04T05:00:00Z to 2026-12-04T08:00:00Z
    Then the backfill lists 4 occurrences and creates 3 executions
    And "hourly-sync" has one execution for each occurrence: 05:00, 06:00, 07:00 and 08:00
    When I backfill "hourly-sync" from 2026-12-04T05:00:00Z to 2026-12-04T08:00:00Z
    Then the backfill lists 4 occurrences and creates 0 executions

  Scenario: Preview a backfill
    Given the current time is 2026-12-04T10:00:00Z
    And "hourly-sync" runs with cron "0 * * * *"
    When I preview a backfill of "hourly-sync" from 2026-12-04T05:00:00Z to 2026-12-04T08:00:00Z
    Then the backfill lists 4 occurrences and creates 0 executions
    And "hourly-sync" has no execution

  Scenario: A backfill cannot reach into the future
    Given the current time is 2026-12-04T10:00:00Z
    And "hourly-sync" runs with cron "0 * * * *"
    When I backfill "hourly-sync" from 2026-12-04T09:00:00Z to 2026-12-04T11:00:00Z
    Then the backfill is refused with code "CRN-BACKFILL-RANGE"
    And "hourly-sync" has no execution

  Scenario: Trigger a recurring job now
    Given the current time is 2026-12-04T10:00:00Z
    And "nightly-report" runs with cron "0 2 * * *"
    When I trigger "nightly-report" now
    Then "nightly-report" has run 1 time
    And the next occurrence of "nightly-report" is 2026-12-05T02:00:00Z

  Scenario: Change a recurring schedule at runtime
    Given the current time is 2026-12-04T10:00:00Z
    And "nightly-report" runs with cron "0 2 * * *"
    When I update the cron of "nightly-report" to "0 3 * * *"
    Then the next occurrence of "nightly-report" is 2026-12-05T03:00:00Z
    And the change is recorded in the audit log

  Scenario: Remove recurring jobs no longer declared in code
    Given "legacy-export" is stored as a recurring job
    And no job class declares "legacy-export" anymore
    When the application starts
    Then "legacy-export" is removed from the recurring jobs

  Scenario: A client-mode application never removes recurring jobs
    Given "nightly-report" is stored as a recurring job
    And an application in client mode does not register "nightly-report"
    When that application starts
    Then "nightly-report" is still stored as a recurring job

  Scenario Outline: A restart within the threshold of an occurrence runs once with RunOnce
    Given "<job>" runs with cron "<cron>"
    And the application was down from <down> to <restart>
    And the misfire policy is "<policy>"
    When the application restarts
    Then executions are created for the <occurrences> occurrences only

    Examples:
      | job         | cron      | down     | restart  | policy  | occurrences            |
      | minute-sync | * * * * * | 18:18:30 | 18:20:30 | RunOnce | 18:20                  |
      | minute-sync | * * * * * | 18:18:30 | 18:20:30 | Skip    | 18:20                  |
      | minute-sync | * * * * * | 18:18:30 | 18:20:30 | RunAll  | 18:19 and 18:20        |
      | hourly-sync | 0 * * * * | 10:05    | 13:00:30 | RunOnce | 13:00                  |
      | hourly-sync | 0 * * * * | 10:05    | 13:00:30 | Skip    | 13:00                  |
      | hourly-sync | 0 * * * * | 10:05    | 13:00:30 | RunAll  | 11:00, 12:00 and 13:00 |
      | hourly-sync | 0 * * * * | 10:05    | 13:05    | RunOnce | 13:00                  |
