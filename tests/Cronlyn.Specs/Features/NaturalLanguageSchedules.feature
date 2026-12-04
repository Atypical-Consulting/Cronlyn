@v1 @ai
Feature: Natural language schedules
  As a developer or an agent
  I want to describe a schedule in plain English
  So that I do not have to write cron expressions by hand

  Scenario: Convert a plain English schedule to cron
    When I parse the schedule "every weekday at 9am Brussels time"
    Then the result is cron "0 9 * * 1-5" with time zone "Europe/Brussels"
    And the result includes the next 5 occurrences for confirmation

  Scenario: Parse common phrases without any LLM
    Given no IChatClient is configured
    When I parse the schedule "every 15 minutes"
    Then the result is cron "*/15 * * * *"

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
