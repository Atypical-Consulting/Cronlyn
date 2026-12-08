@v1
Feature: Cron preview
  As a developer whose users type cron expressions
  I want to validate an expression and see its next occurrences without a running scheduler
  So that a form can refuse a wrong schedule before anything is stored

  # The steps call the static CronlynCron API: no host, no storage, no clock.
  # Only the H comparison builds an in-memory host, to read IJobScheduler.GetNextOccurrencesAsync.

  Scenario Outline: Accept every cron form the scheduler reads
    When I check the cron expression "<cron>" in the time zone "Europe/Brussels"
    Then the expression is valid with no error

    Examples:
      | cron            |
      | 0 6 * * 1-5     |
      | */30 * * * * *  |
      | 0 18 L * *      |
      | 0 9 LW * *      |
      | 0 9 15W * *     |
      | 0 17 * * 5L     |
      | 0 8 * * 1#2     |
      | 0 9 ? * MON-FRI |
      | 0 6 1 JAN,JUL ? |
      | H H(0-5) * * *  |
      | H/15 * * * *    |

  Scenario Outline: Refuse an invalid expression or time zone with the scheduler's message
    When I check the cron expression "<cron>" in the time zone "<zone>"
    Then the expression is invalid with an error starting with "<error>"

    Examples:
      | cron        | zone             | error                                                                           |
      | 0 25 * * *  | Europe/Brussels  | Invalid cron expression '0 25 * * *':                                           |
      | 0 6 * * 1#6 | UTC              | Invalid cron expression '0 6 * * 1#6':                                          |
      | 0 6 * * *   | Europe/Bruxelles | Unknown time zone 'Europe/Bruxelles'. Use an IANA id such as 'Europe/Brussels'. |
      |             | UTC              | The cron expression is empty.                                                   |

  Scenario: Preview the next occurrences in the schedule's time zone
    When I preview 3 occurrences of "0 6 * * 1-5" in "Europe/Brussels" after 2026-12-04T10:00:00Z
    Then the occurrences are 2026-12-07T06:00:00+01:00, 2026-12-08T06:00:00+01:00 and 2026-12-09T06:00:00+01:00

  Scenario: A cron without a time zone is read in UTC
    When I preview 2 occurrences of "0 2 * * *" with no time zone after 2026-12-04T10:00:00Z
    Then the occurrences are 2026-12-05T02:00:00+00:00 and 2026-12-06T02:00:00+00:00

  Scenario: Daylight saving time follows the scheduler's rules
    When I preview 1 occurrence of "30 2 * * *" in "Europe/Brussels" after 2026-03-28T12:00:00Z
    Then the occurrences are 2026-03-29T03:00:00+02:00

  Scenario: H previews the times the recurring job will really have
    Given an in-memory host where "sync-customer" is registered
    When I preview 5 occurrences of "H H(0-5) * * *" in "UTC" after 2026-12-04T10:00:00Z for the recurring job "sync-customer-42"
    Then the occurrences equal those IJobScheduler.GetNextOccurrencesAsync previews for "sync-customer-42" of "sync-customer" with the same schedule

  Scenario: H without a recurring job name is refused
    When I preview 5 occurrences of "H H(0-5) * * *" in "UTC" after 2026-12-04T10:00:00Z
    Then the preview throws an ArgumentException with the message "The cron expression uses H, whose times depend on the recurring job: pass recurringJobName."

  Scenario Outline: The number of occurrences is bounded
    When I preview <count> occurrences of "0 6 * * *" in "UTC" after 2026-12-04T10:00:00Z
    Then the preview throws an ArgumentOutOfRangeException naming "count"

    Examples:
      | count |
      | 0     |
      | 101   |
