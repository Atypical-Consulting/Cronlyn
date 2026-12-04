@v1 @ai
Feature: Natural language schedules
  As a developer or an agent
  I want to describe a schedule in plain English
  So that I do not have to write cron expressions by hand

  Scenario: Convert a plain English schedule to cron
    When I parse the schedule "every weekday at 9am Brussels time"
    Then the result is cron "0 9 * * 1-5" with time zone "Europe/Brussels"
    And the result includes the next 5 occurrences for confirmation

  Scenario Outline: Parse common phrases without any LLM
    Given no IChatClient is configured
    When I parse the schedule "<phrase>"
    Then the result is cron "<cron>" with time zone "<time zone>"

    Examples:
      | phrase                               | cron          | time zone        |
      | every 15 minutes                     | */15 * * * *  | UTC              |
      | every minute                         | * * * * *     | UTC              |
      | every 2 hours                        | 0 */2 * * *   | UTC              |
      | every hour                           | 0 * * * *     | UTC              |
      | every day at 6pm                     | 0 18 * * *    | UTC              |
      | every weekday at 9am                 | 0 9 * * 1-5   | UTC              |
      | every Monday at 08:30                | 30 8 * * 1    | UTC              |
      | every Sunday at 02:00 Brussels time  | 0 2 * * 0     | Europe/Brussels  |
      | every day at 7am in America/New_York | 0 7 * * *     | America/New_York |
      | every weekday at 17:45 New York time | 45 17 * * 1-5 | America/New_York |
      | every Monday at noon UTC             | 0 12 * * 1    | UTC              |

  Scenario: Reject an ambiguous schedule
    Given no IChatClient is configured
    When I parse the schedule "twice a month"
    Then parsing fails with code "CRN-SCHED-AMBIGUOUS"
    And the error proposes 2 or more precise alternatives

  Scenario: Reject an unrecognized schedule without an LLM
    Given no IChatClient is configured
    When I parse the schedule "whenever the moon is full"
    Then parsing fails with code "CRN-SCHED-UNRECOGNIZED"

  Scenario: Fall back to the LLM for a phrase the rules do not recognize
    Given an IChatClient is registered for the model alias "default"
    And the model translates "on the first Monday of every month at 8am" to cron "0 8 1-7 * 1"
    When I parse the schedule "on the first Monday of every month at 8am"
    Then the result is cron "0 8 1-7 * 1"
    And the result includes the next 5 occurrences for confirmation

  Scenario: Describe a cron expression in plain English
    When I describe the cron "0 2 * * 0"
    Then the description is "Every Sunday at 02:00"
