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

  Scenario: A recurring job that names an unknown calendar does not start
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

  Scenario: Skip the days of the month a calendar blocks
    Given the current time is 2026-12-30T10:00:00Z
    And the calendar "month-start" blocks day 1 of every month
    And "daily-digest" runs with cron "0 9 * * *", skipping on "month-start"
    When the clock advances to 2027-01-02T12:00:00Z
    Then "daily-digest" has run 2 times
    And the occurrence of 2027-01-01 is recorded as Skipped with the reason "day 1 of the month in calendar 'month-start'"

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

  Scenario: Compose calendars with include
    Given the current time is 2026-12-24T19:00:00+01:00
    And the calendar "be-holidays" holds 2026-12-25 and 2027-01-01
    And the calendar "outside-business-hours" in time zone "Europe/Brussels" blocks Saturday and Sunday, every day between 18:00 and 08:00, and includes "be-holidays"
    And "send-sms" is postponed on "outside-business-hours"
    When "send-sms" is enqueued
    Then the job is due at 2026-12-28T08:00:00+01:00

  Scenario: Except one calendar from another
    Given the current time is 2026-12-18T10:00:00Z
    And the calendar "working-saturdays" blocks 2026-12-19
    And the calendar "weekends" blocks Saturday and Sunday, except the times of "working-saturdays"
    And "daily-digest" runs with cron "0 9 * * *", skipping on "weekends"
    When the clock advances to 2026-12-20T12:00:00Z
    Then "daily-digest" has run 1 time, at 2026-12-19T09:00:00Z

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

  Scenario: Enqueueing with an unknown calendar is refused
    Given "send-sms" is registered
    When I enqueue "send-sms" postponed on "quiet-hours"
    Then the call is refused with code "CRN-SCHED-INVALID"
    And "send-sms" has no execution

  Scenario: Calendars that include each other do not start
    Given the calendar "a" includes "b"
    And the calendar "b" includes "a"
    When the application tries to start
    Then the start fails with a message naming the calendars "a" and "b"
