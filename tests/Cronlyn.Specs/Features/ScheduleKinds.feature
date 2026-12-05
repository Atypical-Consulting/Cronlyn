@v1
Feature: Schedule kinds
  As a developer
  I want fixed intervals, start and end dates, a maximum number of occurrences, cron extras and load spreading
  So that schedules cron cannot express need no workaround

  Scenario: Run every 45 minutes from a start time
    Given the current time is 2026-12-04T10:00:00Z
    When I register "poll-feed" with the interval "00:45:00" starting at 2026-12-04T10:30:00Z
    Then the next 3 occurrences of "poll-feed" are 2026-12-04T10:30:00Z, 2026-12-04T11:15:00Z and 2026-12-04T12:00:00Z

  Scenario: An interval without a start time counts from the registration
    Given the current time is 2026-12-04T10:00:00Z
    When I register "poll-feed" with the interval "00:45:00"
    Then the next 3 occurrences of "poll-feed" are 2026-12-04T10:45:00Z, 2026-12-04T11:30:00Z and 2026-12-04T12:15:00Z

  Scenario: An interval with a start time in the past keeps its slots
    Given the current time is 2026-12-04T10:00:00Z
    When I register "poll-feed" with the interval "00:45:00" starting at 2026-12-04T09:00:00Z
    Then the next 3 occurrences of "poll-feed" are 2026-12-04T10:30:00Z, 2026-12-04T11:15:00Z and 2026-12-04T12:00:00Z
    When the clock advances to 2026-12-04T10:30:00Z
    Then "poll-feed" has run 1 time, at 2026-12-04T10:30:00Z

  Scenario: An interval of whole days keeps the wall-clock time when clocks go forward
    Given the current time is 2027-03-01T10:00:00Z
    When I register "payroll-check" with the interval "14.00:00:00" starting at 2027-03-20T09:00:00+01:00 in time zone "Europe/Brussels"
    Then the next 3 occurrences of "payroll-check" are 2027-03-20T09:00:00+01:00, 2027-04-03T09:00:00+02:00 and 2027-04-17T09:00:00+02:00

  Scenario: An interval of whole days without a start time keeps its wall-clock time after clocks go forward
    Given the current time is 2027-03-26T02:15:00+01:00
    When I register "nightly-export" with the interval "1.00:00:00" in time zone "Europe/Brussels"
    Then the next 3 occurrences of "nightly-export" are 2027-03-27T02:15:00+01:00, 2027-03-28T03:00:00+02:00 and 2027-03-29T02:15:00+02:00
    When the clock advances to 2027-03-29T12:00:00+02:00
    Then "nightly-export" has run 3 times, at 2027-03-27T02:15:00+01:00, 2027-03-28T03:00:00+02:00 and 2027-03-29T02:15:00+02:00

  Scenario: The preview of a whole-day interval keeps its wall-clock time when its next occurrence falls in the missing hour
    Given the current time is 2027-03-26T02:15:00+01:00
    When I register "nightly-export" with the interval "1.00:00:00" in time zone "Europe/Brussels"
    And the clock advances to 2027-03-27T12:00:00+01:00
    Then the next 3 occurrences of "nightly-export" are 2027-03-28T03:00:00+02:00, 2027-03-29T02:15:00+02:00 and 2027-03-30T02:15:00+02:00

  Scenario: A backfill of a whole-day interval keeps its wall-clock time when its last occurrence fell in the missing hour
    Given the current time is 2027-03-26T02:15:00+01:00
    When I register "nightly-export" with the interval "1.00:00:00" in time zone "Europe/Brussels"
    And the clock advances to 2027-03-28T12:00:00+02:00
    And I pause "nightly-export"
    And the clock advances to 2027-03-30T12:00:00+02:00
    And I preview a backfill of "nightly-export" from 2027-03-27T00:00:00+01:00 to 2027-03-30T12:00:00+02:00
    Then the backfill lists the occurrences 2027-03-27T02:15:00+01:00, 2027-03-28T03:00:00+02:00, 2027-03-29T02:15:00+02:00 and 2027-03-30T02:15:00+02:00

  Scenario: An interval shorter than a day runs on elapsed time when clocks go back
    Given the current time is 2026-10-24T21:00:00Z
    When I register "poll-feed" with the interval "01:00:00" starting at 2026-10-24T22:00:00Z in time zone "Europe/Brussels"
    Then the next 5 occurrences of "poll-feed" are 2026-10-25T00:00:00+02:00, 2026-10-25T01:00:00+02:00, 2026-10-25T02:00:00+02:00, 2026-10-25T02:00:00+01:00 and 2026-10-25T03:00:00+01:00

  Scenario: An interval measured from the end of the previous run
    Given the current time is 2026-12-04T10:00:00Z
    And each run of "poll-feed" needs 3 minutes
    And "poll-feed" runs every "00:10:00" after the previous run ends
    When the clock advances to 2026-12-04T10:40:00Z
    Then "poll-feed" started at 2026-12-04T10:10:00Z, 2026-12-04T10:23:00Z and 2026-12-04T10:36:00Z

  Scenario: An interval measured from the end of the previous run runs once after downtime
    Given the current time is 2026-12-04T10:00:00Z
    And each run of "poll-feed" needs 3 minutes
    And "poll-feed" runs every "00:10:00" after the previous run ends
    And the clock advances to 2026-12-04T10:15:00Z
    When the application is stopped until 2026-12-04T13:05:00Z
    And the clock advances to 2026-12-04T13:20:00Z
    Then "poll-feed" started at 2026-12-04T10:10:00Z, 2026-12-04T13:05:00Z and 2026-12-04T13:18:00Z

  Scenario: An interval measured from the end of the previous run ends at its end date
    Given the current time is 2026-12-04T10:00:00Z
    And each run of "poll-feed" needs 3 minutes
    And "poll-feed" runs every "00:10:00" after the previous run ends, until 2026-12-04T10:35:00Z
    When the clock advances to 2026-12-04T11:00:00Z
    Then "poll-feed" started at 2026-12-04T10:10:00Z and 2026-12-04T10:23:00Z
    And the recurring job "poll-feed" has ended, with no next occurrence

  Scenario: A schedule measured from the end of the previous run cannot be backfilled
    Given the current time is 2026-12-04T10:00:00Z
    And "poll-feed" runs every "00:10:00" after the previous run ends
    When I backfill "poll-feed" from 2026-12-04T05:00:00Z to 2026-12-04T08:00:00Z
    Then the call is refused with code "CRN-SCHED-INVALID"

  Scenario: No occurrence before the start date
    Given the current time is 2026-12-04T10:00:00Z
    When I register "launch-campaign" with cron "0 9 * * *" starting at 2026-12-10T00:00:00Z
    Then the next occurrence of "launch-campaign" is 2026-12-10T09:00:00Z

  Scenario: A recurring job ends after its end date
    Given the current time is 2026-12-04T10:00:00Z
    And "daily-reminder" runs with cron "0 9 * * *" until 2026-12-06T09:00:00Z
    When the clock advances to 2026-12-10T12:00:00Z
    Then "daily-reminder" has run 2 times
    And the recurring job "daily-reminder" has ended, with no next occurrence

  Scenario: A recurring job ends after its maximum number of occurrences
    Given the current time is 2026-12-04T10:00:00Z
    And "daily-reminder" runs with cron "0 9 * * *" at most 3 times
    When the clock advances to 2026-12-10T12:00:00Z
    Then "daily-reminder" has run 3 times
    And the recurring job "daily-reminder" has ended, with no next occurrence

  Scenario: Overlap skips count toward the maximum number of occurrences
    Given the current time is 2026-12-04T05:59:00Z
    And each run of "hourly-sync" needs 90 minutes
    And "hourly-sync" runs with cron "0 * * * *" at most 3 times
    When the clock advances to 2026-12-04T12:00:00Z
    Then "hourly-sync" started 2 times, at 06:00 and 08:00
    And the 07:00 occurrence of "hourly-sync" is recorded as "Skipped"
    And the recurring job "hourly-sync" has ended, with no next occurrence

  Scenario: Extending the end date of an ended recurring job revives it
    Given the current time is 2026-12-04T10:00:00Z
    And "daily-reminder" runs with cron "0 9 * * *" until 2026-12-06T09:00:00Z
    And the clock advances to 2026-12-06T12:00:00Z
    When I change the end date of "daily-reminder" to 2026-12-08T09:00:00Z
    Then the next occurrence of "daily-reminder" is 2026-12-07T09:00:00Z

  Scenario Outline: Cron extras L, W and #
    Given the current time is 2026-12-31T12:00:00Z
    When I register "month-end" with cron "<cron>"
    Then the next 3 occurrences of "month-end" are <first>, <second> and <third>

    Examples:
      | cron        | first                | second               | third                |
      | 0 8 * * 1#2 | 2027-01-11T08:00:00Z | 2027-02-08T08:00:00Z | 2027-03-08T08:00:00Z |
      | 0 18 L * *  | 2026-12-31T18:00:00Z | 2027-01-31T18:00:00Z | 2027-02-28T18:00:00Z |
      | 0 17 * * 5L | 2027-01-29T17:00:00Z | 2027-02-26T17:00:00Z | 2027-03-26T17:00:00Z |
      | 0 9 LW * *  | 2027-01-29T09:00:00Z | 2027-02-26T09:00:00Z | 2027-03-31T09:00:00Z |

  Scenario Outline: Quartz-style question marks and day and month names
    Given the current time is 2026-12-31T12:00:00Z
    When I register "weekday-report" with cron "<cron>"
    Then the next 3 occurrences of "weekday-report" are <first>, <second> and <third>

    Examples:
      | cron              | first                | second               | third                |
      | 0 9 ? * MON-FRI   | 2027-01-01T09:00:00Z | 2027-01-04T09:00:00Z | 2027-01-05T09:00:00Z |
      | 0 6 1 JAN,JUL ?   | 2027-01-01T06:00:00Z | 2027-07-01T06:00:00Z | 2028-01-01T06:00:00Z |

  Scenario: H spreads recurring jobs of the same schedule over the hours
    Given the current time is 2026-12-04T10:00:00Z
    And "sync-customer" is registered
    When I add or update the recurring job "sync-customer-42" for "sync-customer" with cron "H H(0-5) * * *"
    And I add or update the recurring job "sync-customer-43" for "sync-customer" with cron "H H(0-5) * * *"
    Then the next occurrence of "sync-customer-42" is 2026-12-05T04:57:00Z
    And the next occurrence of "sync-customer-43" is 2026-12-05T05:06:00Z

  Scenario: H picks the same time after a restart
    Given the current time is 2026-12-04T10:00:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "H H(0-5) * * *"
    When the application restarts
    Then the next occurrence of "sync-customer-42" is 2026-12-05T04:57:00Z

  Scenario Outline: An invalid schedule is refused before anything is stored
    Given "sync-customer" is registered
    When I add or update the recurring job "sync-customer-42" for "sync-customer" with the schedule <schedule>
    Then the call is refused with code "CRN-SCHED-INVALID"
    And the error message names "<field>"
    And no recurring job is stored for "sync-customer"

    Examples:
      | schedule                                                                                    | field           |
      | { "cron": "0 6 * * *", "interval": "01:00:00" }                                             | Interval        |
      | { "timeZone": "Europe/Brussels" }                                                           | Cron            |
      | { "cron": "0 6 * * *", "afterCompletion": true }                                            | AfterCompletion |
      | { "interval": "00:00:00.500" }                                                              | Interval        |
      | { "cron": "0 6 * * *", "startAt": "2027-01-02T00:00:00Z", "endAt": "2027-01-01T00:00:00Z" } | EndAt           |
      | { "cron": "0 6 * * *", "maxOccurrences": 0 }                                                | MaxOccurrences  |
      | { "cron": "0 6 * * *", "skipOn": "no-such-calendar" }                                       | SkipOn          |
