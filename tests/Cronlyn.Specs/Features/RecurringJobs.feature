@v1
Feature: Recurring jobs
  As a developer or an operator
  I want a job type to have several recurring schedules, each with its own name, payload and schedule, managed at runtime
  So that one job class serves every customer, region or tenant on its own timetable

  Scenario: The schedule declared in code is the recurring job named after the job
    Given the current time is 2026-12-04T10:00:00Z
    And "nightly-report" runs with cron "0 2 * * *"
    When the application starts
    Then the recurring job "nightly-report" exists for the job "nightly-report" with the source "Code"

  Scenario: Declare several recurring jobs for one job in code
    Given the current time is 2026-12-04T10:00:00Z
    And "sync-customer" runs with cron "0 2 * * *" and the payload { "region": "eu" }
    And "sync-customer" also runs as "sync-customer-us" with cron "0 8 * * *" and the payload { "region": "us" }
    When the clock advances to 2026-12-05T12:00:00Z
    Then "sync-customer" has run 2 times, once with the payload { "region": "eu" } at 2026-12-05T02:00:00Z and once with the payload { "region": "us" } at 2026-12-05T08:00:00Z

  Scenario: Two declarations with the same recurring job name do not start
    Given "sync-customer" runs with cron "0 2 * * *"
    And "sync-customer" also runs as "sync-customer" with cron "0 8 * * *"
    When the application tries to start
    Then the start fails with a message naming the recurring job "sync-customer"

  Scenario: Add a recurring job at runtime
    Given the current time is 2026-12-04T10:00:00Z
    And "sync-customer" is registered
    When I add or update the recurring job "sync-customer-42" for "sync-customer" with cron "0 6 * * *" in time zone "Europe/Brussels" and the payload { "customerId": 42 }
    Then the result is "Created"
    And the next occurrence of "sync-customer-42" is 2026-12-05T06:00:00+01:00
    And the audit log records "schedule-recurring" for "sync-customer-42"
    When the clock advances to 2026-12-05T06:00:00+01:00
    Then "sync-customer" has run 1 time, with the payload { "customerId": 42 }

  Scenario: Adding the same recurring job again changes nothing
    Given the current time is 2026-12-04T10:00:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *" and the payload { "customerId": 42 }
    And the clock advances to 2026-12-04T11:00:00Z
    When I add or update the recurring job "sync-customer-42" for "sync-customer" with cron "0 6 * * *" and the payload { "customerId": 42 }
    Then the result is "Unchanged"
    And the recurring job "sync-customer-42" was last updated at 2026-12-04T10:00:00Z
    And the audit log has no entry for "sync-customer-42" after its creation

  Scenario: Updating a recurring job replaces its payload and its schedule
    Given the current time is 2026-12-04T10:00:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *" in time zone "Europe/Brussels" and the payload { "customerId": 42 }
    And the clock advances to 2026-12-04T11:00:00Z
    When I add or update the recurring job "sync-customer-42" for "sync-customer" with cron "0 7 * * *" and the payload { "customerId": 42, "full": true }
    Then the result is "Updated"
    And the recurring job "sync-customer-42" has the cron "0 7 * * *" in time zone "UTC" and the payload { "customerId": 42, "full": true }
    And the recurring job "sync-customer-42" was last updated at 2026-12-04T11:00:00Z
    And the audit log records "update-schedule" for "sync-customer-42"

  Scenario: Updating a paused recurring job keeps it paused with its reason
    Given the current time is 2026-12-04T10:00:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    And the recurring job "sync-customer-42" is paused with the reason "customer on hold"
    When I add or update the recurring job "sync-customer-42" for "sync-customer" with cron "0 7 * * *"
    Then the result is "Updated"
    And the recurring job "sync-customer-42" is paused with the reason "customer on hold"

  Scenario: A change of timing restarts the schedule at the change, without a catch-up run
    Given the current time is 2026-12-04T01:00:00Z
    And "nightly-report" runs with cron "0 2 * * *"
    And the clock advances to 2026-12-04T10:00:00Z
    And "nightly-report" has run 1 time
    When I update the cron of "nightly-report" to "0 3 * * *"
    Then the next occurrence of "nightly-report" is 2026-12-05T03:00:00Z
    And "nightly-report" has run 1 time

  Scenario: A runtime change to a declared recurring job is kept across restarts
    Given the current time is 2026-12-04T10:00:00Z
    And "nightly-report" runs with cron "0 2 * * *"
    When I update the cron of "nightly-report" to "0 3 * * *"
    And the application restarts
    Then the recurring job "nightly-report" has the cron "0 3 * * *" in time zone "UTC"

  Scenario Outline: The upgrade from 0.1 keeps a runtime change while the declaration is unchanged
    Given the current time is 2026-12-04T10:00:00Z
    And 0.1 stored the recurring job "nightly-report" with cron "0 3 * * *", changed at runtime from the declared cron "0 2 * * *"
    And "nightly-report" runs with cron "<declared>"
    When the application starts
    Then the recurring job "nightly-report" has the cron "<kept>" in time zone "UTC"

    Examples:
      | declared  | kept      |
      | 0 2 * * * | 0 3 * * * |
      | 0 4 * * * | 0 4 * * * |

  Scenario: A recurring job name cannot move to another job type
    Given "sync-customer" and "charge-order" are registered
    And the recurring job "customer-42" runs "sync-customer" with cron "0 6 * * *"
    When I add or update the recurring job "customer-42" for "charge-order" with cron "0 6 * * *"
    Then the call is refused with code "CRN-RECURRING-CONFLICT"
    And the recurring job "customer-42" still runs "sync-customer"

  Scenario Outline: An invalid recurring job name is refused
    Given "sync-customer" is registered
    When I add or update the recurring job "<name>" for "sync-customer" with cron "0 6 * * *"
    Then the call is refused with code "CRN-SCHED-INVALID"
    And no recurring job is stored for "sync-customer"

    Examples:
      | name        |
      | customer 42 |
      | customer/42 |
      | customer?42 |
      | customer%42 |
      | -customer   |

  Scenario: List the recurring jobs of a job type, one page at a time
    Given "sync-customer" and "nightly-report" are registered
    And the recurring job "sync-customer-43" runs "sync-customer" with cron "0 6 * * *"
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 7 * * *"
    And "nightly-report" runs with cron "0 2 * * *"
    When I query the recurring jobs of "sync-customer" with a limit of 1
    Then the page lists "sync-customer-42" and has a next cursor
    When I query the next page
    Then the page lists "sync-customer-43" and has no next cursor

  Scenario: Remove a recurring job created at runtime
    Given the current time is 2026-12-04T10:00:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    When I remove the recurring job "sync-customer-42"
    Then the removal returns true
    And the audit log records "remove-recurring" for "sync-customer-42"
    When the clock advances by 2 days
    Then "sync-customer" has not run
    When I remove the recurring job "sync-customer-42"
    Then the removal returns false

  Scenario: A recurring job declared in code cannot be removed at runtime
    Given "nightly-report" runs with cron "0 2 * * *"
    When I remove the recurring job "nightly-report"
    Then the call is refused with code "CRN-RECURRING-DECLARED"
    And the recurring job "nightly-report" still exists

  Scenario: Acting on a recurring job that does not exist
    Given the scheduler is running
    When I pause the recurring job "sync-customer-99"
    Then the call is refused with code "CRN-NOT-FOUND"

  Scenario: Updating or removing a recurring job leaves its waiting executions alone
    Given the current time is 2026-12-04T05:59:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *" and the payload { "customerId": 42 }
    And no worker is free
    And the clock advances to 2026-12-04T06:00:00Z
    When I add or update the recurring job "sync-customer-42" for "sync-customer" with cron "0 6 * * *" and the payload { "customerId": 7 }
    And I remove the recurring job "sync-customer-42"
    And a worker is free
    Then "sync-customer" has run 1 time, with the payload { "customerId": 42 }

  Scenario: A recurring job created at runtime survives a restart
    Given the current time is 2026-12-04T10:00:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    When the application restarts
    And the clock advances to 2026-12-05T06:00:00Z
    Then "sync-customer" has run 1 time

  Scenario: Remove a recurring job whose declaration was deleted from the code
    Given the node is named "node-a"
    And "nightly-report" is stored as a recurring job declared in code
    And "nightly-report" is registered without a schedule
    When the application starts
    Then "nightly-report" is removed from the recurring jobs
    And the audit log records "remove-recurring" for "nightly-report" by "startup:node-a"

  Scenario: A node that does not register a job type leaves its recurring jobs alone
    Given "nightly-report" is stored as a recurring job declared in code
    And the recurring job "sync-customer-42" is stored for "sync-customer" with the source "Runtime"
    And only "charge-order" is registered
    When the application starts
    Then the recurring jobs "nightly-report" and "sync-customer-42" still exist

  Scenario: Every node creates one execution per occurrence of a runtime recurring job
    Given 3 nodes are running
    And the current time is 2026-12-04T05:59:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    When the clock advances to 2026-12-04T06:00:00Z
    Then exactly one execution is created for the 06:00 occurrence of "sync-customer-42"

  Scenario: An enqueue filter runs once per occurrence on 3 nodes
    Given 3 nodes are running
    And the current time is 2026-12-04T05:59:00Z
    And an enqueue filter records every job it sees
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    When the clock advances to 2026-12-04T06:00:00Z
    Then the enqueue filter saw the 06:00 occurrence of "sync-customer-42" 1 time
    And exactly one execution is created for the 06:00 occurrence of "sync-customer-42"

  Scenario: An occurrence claimed by a node that crashed before storing it is stored once by another node
    Given 2 nodes are running
    And the current time is 2026-12-04T05:59:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    And the node that claims the 06:00 occurrence of "sync-customer-42" crashes before storing it
    When the clock advances to 2026-12-04T06:02:00Z
    Then exactly one execution is created for the 06:00 occurrence of "sync-customer-42", at 2026-12-04T06:01:00Z

  Scenario: The overlap policy applies per recurring job
    Given the current time is 2026-12-04T05:59:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 * * * *" and the payload { "customerId": 42 }
    And the recurring job "sync-customer-43" runs "sync-customer" with cron "0 * * * *" and the payload { "customerId": 43 }
    And each run of "sync-customer" needs 90 minutes
    When the clock advances to 2026-12-04T07:00:00Z
    Then the 07:00 occurrences of "sync-customer-42" and "sync-customer-43" are recorded as "Skipped"
    And "sync-customer" started 2 times, at 06:00, once for each customer

  Scenario: Preview a schedule before storing it
    Given the current time is 2026-12-04T10:00:00Z
    And "sync-customer" is registered
    When I preview the schedule with cron "0 6 * * 1-5" in time zone "Europe/Brussels" for the recurring job "sync-customer-42" of "sync-customer"
    Then the preview lists 2026-12-07T06:00:00+01:00, 2026-12-08T06:00:00+01:00, 2026-12-09T06:00:00+01:00, 2026-12-10T06:00:00+01:00 and 2026-12-11T06:00:00+01:00
    And no recurring job is stored for "sync-customer"

  Scenario: Declare recurring jobs in configuration
    Given the current time is 2026-12-04T10:00:00Z
    And "sync-customer" is registered
    And the configuration section "Cronlyn:RecurringJobs" holds:
      | key                       | value                |
      | sync-customer-eu:Job      | sync-customer        |
      | sync-customer-eu:Cron     | 0 2 * * *            |
      | sync-customer-eu:TimeZone | Europe/Brussels      |
      | sync-customer-eu:Payload  | {"region":"eu"}      |
      | sync-customer-us:Job      | sync-customer        |
      | sync-customer-us:Interval | 06:00:00             |
      | sync-customer-us:StartAt  | 2026-12-04T12:00:00Z |
    And Cronlyn reads its recurring jobs from "Cronlyn:RecurringJobs"
    When the application starts
    Then the recurring job "sync-customer-eu" exists for the job "sync-customer" with the source "Configuration"
    And the next occurrence of "sync-customer-eu" is 2026-12-05T02:00:00+01:00
    And the next occurrence of "sync-customer-us" is 2026-12-04T12:00:00Z

  Scenario: Switch a recurring job from configuration off
    Given "cleanup" is stored as a recurring job declared in configuration
    And the configuration section "Cronlyn:RecurringJobs" holds:
      | key             | value     |
      | cleanup:Job     | cleanup   |
      | cleanup:Cron    | 0 3 * * * |
      | cleanup:Enabled | false     |
    And Cronlyn reads its recurring jobs from "Cronlyn:RecurringJobs"
    When the application starts
    Then "cleanup" is removed from the recurring jobs

  Scenario: A missing configuration section removes nothing
    Given "cleanup" is registered
    And "cleanup" is stored as a recurring job declared in configuration
    And the configuration has no section "Cronlyn:RecurringJobs"
    And Cronlyn reads its recurring jobs from "Cronlyn:RecurringJobs"
    When the application starts
    Then the recurring job "cleanup" still exists

  Scenario: A node that does not read the configuration leaves its recurring jobs alone
    Given "cleanup" is registered
    And "cleanup" is stored as a recurring job declared in configuration
    And Cronlyn does not read recurring jobs from configuration
    When the application starts
    Then the recurring job "cleanup" still exists

  Scenario: An invalid configuration entry does not start
    Given "cleanup" is registered
    And the configuration section "Cronlyn:RecurringJobs" holds:
      | key              | value   |
      | cleanup:Job      | cleanup |
      | cleanup:Interval | soon    |
    And Cronlyn reads its recurring jobs from "Cronlyn:RecurringJobs"
    When the application tries to start
    Then the start fails with a message naming "Cronlyn:RecurringJobs:cleanup:Interval"
