@v1
Feature: Calendars
  As a developer
  I want calendars of holidays, weekends and closed hours that skip or postpone executions
  So that jobs never run when the business, a partner or a customer is closed

  Scenario: Skip a recurring job on given dates
    Given the current time is 2026-12-24T12:00:00Z
    And "nightly-report" runs with cron "0 2 * * *", except on 2026-12-25
    When the clock advances to 2026-12-26T12:00:00Z
    Then "nightly-report" has run 1 time
    And the occurrence of 2026-12-25 is recorded as Skipped with the reason "holiday 2026-12-25"

  Scenario: Skip a recurring job on the dates of a shared calendar
    Given the current time is 2026-12-24T12:00:00Z
    And the calendar "be-holidays" holds 2026-12-25 and 2027-01-01
    And "nightly-report" runs with cron "0 2 * * *" in time zone "Europe/Brussels", except on the dates of "be-holidays"
    When the clock advances to 2026-12-26T12:00:00Z
    Then "nightly-report" has run 1 time
    And the occurrence of 2026-12-25 is recorded as Skipped with the reason "holiday 2026-12-25 in calendar 'be-holidays'"

  Scenario: A recurring job declared in code that names an unknown calendar does not start
    Given "nightly-report" runs with cron "0 2 * * *", except on the dates of "be-holidays"
    When the application tries to start
    Then the start fails with a message naming the calendar "be-holidays"

  Scenario: Skip the days of the week a calendar blocks
    Given the current time is 2026-12-04T10:00:00Z
    And the calendar "weekends" blocks Saturday and Sunday
    And "daily-digest" runs with cron "0 9 * * *", skipping on "weekends"
    When the clock advances to 2026-12-08T12:00:00Z
    Then "daily-digest" has run 2 times
    And the occurrence of 2026-12-05 is recorded as Skipped with the reason "Saturday in calendar 'weekends'"

  Scenario: Skip a date that comes back every year
    Given the current time is 2027-12-24T12:00:00Z
    And the calendar "christmas" blocks December 25 every year
    And "nightly-report" runs with cron "0 2 * * *", skipping on "christmas"
    When the clock advances to 2027-12-26T12:00:00Z
    Then "nightly-report" has run 1 time
    And the occurrence of 2027-12-25 is recorded as Skipped with the reason "holiday 2027-12-25 in calendar 'christmas'"

  Scenario: Skip the dates of a holiday provider
    Given the current time is 2026-12-24T12:00:00Z
    And a holiday provider returns 2026-12-25 for the year 2026
    And the calendar "be-holidays" takes its holidays from that provider
    And "nightly-report" runs with cron "0 2 * * *", skipping on "be-holidays"
    When the clock advances to 2026-12-26T12:00:00Z
    Then "nightly-report" has run 1 time
    And the occurrence of 2026-12-25 is recorded as Skipped with the reason "holiday 2026-12-25 in calendar 'be-holidays'"
    And the holiday provider was asked for the year 2026

  Scenario: A holiday provider is asked once per year in a scheduler cycle
    Given the current time is 2026-12-04T05:59:00Z
    And a holiday provider returns 2026-12-25 for the year 2026
    And the calendar "be-holidays" takes its holidays from that provider
    And 20 recurring jobs of "sync-customer" run with cron "0 6 * * *", skipping on "be-holidays"
    When the clock advances to 2026-12-04T06:00:00Z
    Then 20 executions of "sync-customer" are created
    And the holiday provider was asked 1 time for the year 2026

  Scenario: A holiday provider that throws pushes the recurring job 1 minute on without blocking the others
    Given the current time is 2026-12-24T01:59:00Z
    And a holiday provider that throws
    And the calendar "be-holidays" takes its holidays from that provider
    And "nightly-report" runs with cron "0 2 * * *", skipping on "be-holidays"
    And "hourly-sync" runs with cron "0 * * * *"
    When the clock advances to 2026-12-24T02:00:30Z
    Then "hourly-sync" has run 1 time, at 2026-12-24T02:00:00Z
    And "nightly-report" has not run
    And the recurring job "nightly-report" is due again at 2026-12-24T02:01:00Z

  Scenario: A stored recurring job that names an unknown calendar is left alone
    Given the current time is 2026-12-04T10:00:00Z
    And "sync-customer" is registered
    And the recurring job "sync-customer-42" is stored for "sync-customer" with cron "0 * * * *", skipping on "old-holidays"
    And the recurring job "sync-customer-43" runs "sync-customer" with cron "0 11 * * *"
    When the application starts
    And the clock advances to 2026-12-04T11:30:00Z
    Then the scheduler is running
    And "sync-customer" has run 1 time, for "sync-customer-43" at 2026-12-04T11:00:00Z
    And a warning names the recurring job "sync-customer-42" and the calendar "old-holidays"

  Scenario: A daily window of zero length does not start
    Given the calendar "broken" blocks every day between 08:00 and 08:00
    When the application tries to start
    Then the start fails with a message naming the calendar "broken"

  Scenario: Calendar skips do not count toward the maximum number of occurrences
    Given the current time is 2026-12-04T10:00:00Z
    And the calendar "weekends" blocks Saturday and Sunday
    And "daily-digest" runs with cron "0 9 * * *" at most 3 times, skipping on "weekends"
    When the clock advances to 2026-12-10T12:00:00Z
    Then "daily-digest" has run 3 times, at 2026-12-07T09:00:00Z, 2026-12-08T09:00:00Z and 2026-12-09T09:00:00Z

  Scenario: A calendar's own time zone decides the date
    Given the current time is 2026-12-24T00:00:00Z
    And the calendar "nz-christmas" in time zone "Pacific/Auckland" blocks 2026-12-25
    And "noon-sync" runs with cron "0 12 * * *", skipping on "nz-christmas"
    When the clock advances to 2026-12-25T13:00:00Z
    Then "noon-sync" has run 1 time, at 2026-12-25T12:00:00Z
    And the occurrence of 2026-12-24T12:00:00Z is recorded as Skipped with the reason "holiday 2026-12-25 in calendar 'nz-christmas'"

  Scenario: Postpone a job enqueued during quiet hours that cross midnight
    Given the current time is 2026-12-04T22:30:00+01:00
    And the calendar "quiet-hours" in time zone "Europe/Brussels" blocks every day between 22:00 and 07:00
    And "send-sms" is postponed on "quiet-hours"
    When "send-sms" is enqueued
    Then the job state is "Scheduled"
    And the job is due at 2026-12-05T07:00:00+01:00, postponed from 2026-12-04T21:30:00Z with the reason "22:00-07:00 in calendar 'quiet-hours'"
    When the clock advances to 2026-12-05T07:00:00+01:00
    Then "send-sms" has run 1 time

  Scenario: Postpone one call only
    Given the current time is 2026-12-04T22:30:00+01:00
    And the calendar "quiet-hours" in time zone "Europe/Brussels" blocks every day between 22:00 and 07:00
    And "send-sms" is registered
    When I enqueue "send-sms" postponed on "quiet-hours"
    Then the job is due at 2026-12-05T07:00:00+01:00
    When I enqueue "send-sms"
    Then "send-sms" has run 1 time

  Scenario: Skip a delayed job due on a blocked date
    Given the current time is 2026-12-24T10:00:00Z
    And the calendar "be-holidays" holds 2026-12-25 and 2027-01-01
    And "send-reminder" is registered
    When I schedule "send-reminder" to run at 2026-12-25T09:00:00Z, skipping on "be-holidays"
    Then the job state is "Skipped"
    And the job's skip reason is "holiday 2026-12-25 in calendar 'be-holidays'"

  Scenario: Postpone a monthly occurrence to the next business day
    Given the current time is 2027-09-20T10:00:00Z
    And the calendar "non-business-days" blocks Saturday and Sunday
    And "payroll" runs with cron "0 9 25 * *", postponed on "non-business-days"
    When the clock advances to 2027-09-28T12:00:00Z
    Then "payroll" has run 1 time, at 2027-09-27T09:00:00Z
    And that execution was postponed from 2027-09-25T09:00:00Z

  Scenario: An hourly job blocked overnight runs once in the morning
    Given the current time is 2026-12-07T17:30:00Z
    And the calendar "outside-business-hours" blocks every day between 18:00 and 08:00
    And "poll-partner" runs with cron "0 * * * *", postponed on "outside-business-hours"
    When the clock advances to 2026-12-08T08:30:00Z
    Then "poll-partner" has run 1 time, at 2026-12-08T08:00:00Z
    And 14 occurrences of "poll-partner" are recorded as Skipped, from 18:00 to 07:00

  Scenario: One calendar combines days, hours and dates
    Given the current time is 2026-12-24T19:00:00+01:00
    And the calendar "outside-business-hours" in time zone "Europe/Brussels" blocks Saturday and Sunday, every day between 18:00 and 08:00, 2026-12-25 and 2027-01-01
    And "send-sms" is postponed on "outside-business-hours"
    When "send-sms" is enqueued
    Then the job is due at 2026-12-28T08:00:00+01:00

  Scenario: A calendar's exceptions are never blocked
    Given the current time is 2026-12-18T10:00:00Z
    And the calendar "weekends" blocks Saturday and Sunday, except 2026-12-19
    And "daily-digest" runs with cron "0 9 * * *", skipping on "weekends"
    When the clock advances to 2026-12-20T12:00:00Z
    Then "daily-digest" has run 1 time, at 2026-12-19T09:00:00Z

  Scenario: A postponed time that falls in the daylight saving gap moves to the first valid instant
    Given the current time is 2027-03-28T01:30:00+01:00
    And the calendar "night" in time zone "Europe/Brussels" blocks every day between 00:00 and 02:30
    And "send-sms" is postponed on "night"
    When "send-sms" is enqueued
    Then the job is due at 2027-03-28T03:00:00+02:00

  Scenario: Postponing jumps over the dates a job skips
    Given the current time is 2026-12-24T22:30:00+01:00
    And the calendar "quiet-hours" in time zone "Europe/Brussels" blocks every day between 22:00 and 07:00
    And the calendar "be-holidays" holds 2026-12-25 and 2027-01-01
    And "send-sms" is postponed on "quiet-hours" and skips on "be-holidays"
    When "send-sms" is enqueued
    Then the job is due at 2026-12-26T07:00:00+01:00

  Scenario: A retry is postponed out of blocked times
    Given the current time is 2026-12-04T21:59:59+01:00
    And the calendar "quiet-hours" in time zone "Europe/Brussels" blocks every day between 22:00 and 07:00
    And "send-sms" is postponed on "quiet-hours"
    And "send-sms" fails on its first attempt
    When "send-sms" is enqueued
    Then the job state is "Scheduled"
    And the job is due at 2026-12-05T07:00:00+01:00 for its second attempt

  Scenario: Postponing gives up after 366 days
    Given the current time is 2026-12-04T10:00:00Z
    And the calendar "never" blocks Monday, Tuesday, Wednesday, Thursday, Friday, Saturday and Sunday
    And "send-sms" is postponed on "never"
    When "send-sms" is enqueued
    Then the job state is "Skipped"
    And the job's skip reason is "no time allowed by calendar 'never' within 366 days"

  Scenario: The next occurrences leave out the skipped ones
    Given the current time is 2026-12-23T12:00:00Z
    And the calendar "be-holidays" holds 2026-12-25 and 2027-01-01
    And "nightly-report" runs with cron "0 2 * * *" in time zone "Europe/Brussels", except on the dates of "be-holidays"
    Then the next 3 occurrences of "nightly-report" are 2026-12-24T02:00:00+01:00, 2026-12-26T02:00:00+01:00 and 2026-12-27T02:00:00+01:00

  Scenario: The preview of a schedule not stored yet applies the job's calendars
    Given the current time is 2026-12-23T12:00:00Z
    And the calendar "be-holidays" holds 2026-12-25 and 2027-01-01
    And "sync-customer" skips on "be-holidays"
    When I preview the schedule with cron "0 6 * * *" for the recurring job "sync-customer-42" of "sync-customer"
    Then the preview lists 2026-12-24T06:00:00Z, 2026-12-26T06:00:00Z, 2026-12-27T06:00:00Z, 2026-12-28T06:00:00Z and 2026-12-29T06:00:00Z

  Scenario: Enqueueing with an unknown calendar is refused
    Given "send-sms" is registered
    When I enqueue "send-sms" postponed on "quiet-hours"
    Then the call is refused with code "CRN-SCHED-INVALID"
    And "send-sms" has no execution
