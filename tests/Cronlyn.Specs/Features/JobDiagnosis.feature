@v1
Feature: Job diagnosis
  As an operator or an agent
  I want to ask why a job did not run
  So that I find what holds it back without reading the code

  Scenario: A paused recurring job in a paused queue
    Given "nightly-report" runs with cron "0 2 * * *"
    When I pause "nightly-report"
    And I pause the queue "default"
    And I ask why "nightly-report" did not run
    Then the diagnosis finds "Paused" and "QueuePaused"
    And the "Paused" finding says "The recurring job 'nightly-report' is paused by code since 2026-12-04T10:00:00Z: its occurrences create no execution until it is resumed."

  Scenario: An occurrence missed while no node was up
    Given "hourly-sync" runs with cron "0 * * * *"
    And the application was down from 10:05 to 13:05
    And the misfire policy is "Skip"
    When the application restarts
    And I ask why "hourly-sync" did not run
    Then the diagnosis finds "Misfired" and "NotDueYet"

  Scenario: An occurrence skipped on a holiday
    Given the current time is 2026-12-24T12:00:00Z
    And "nightly-report" runs with cron "0 2 * * *", except on 2026-12-25
    When the clock advances to 2026-12-25T12:00:00Z
    And I ask why "nightly-report" did not run
    Then the diagnosis finds "CalendarSkipped"
    And the "CalendarSkipped" finding says "The occurrence of 2026-12-25T02:00:00.0000000+00:00 was skipped: holiday 2026-12-25."

  Scenario: An execution postponed by a calendar
    Given the current time is 2026-12-04T22:30:00+01:00
    And the calendar "quiet-hours" in time zone "Europe/Brussels" blocks every day between 22:00 and 07:00
    And "send-sms" is postponed on "quiet-hours"
    When "send-sms" is enqueued
    And I ask why "send-sms" did not run
    Then the diagnosis finds "Postponed"
    And the "Postponed" finding says "The execution is postponed from 2026-12-04T21:30:00.0000000+00:00 to 2026-12-05T06:00:00.0000000+00:00: 22:00-07:00 in calendar 'quiet-hours'."

  Scenario: A recurring job that has ended
    Given the current time is 2026-12-04T10:00:00Z
    And "daily-reminder" runs with cron "0 9 * * *" at most 3 times
    When the clock advances to 2026-12-10T12:00:00Z
    And I ask why "daily-reminder" did not run
    Then the diagnosis finds "Ended"
    And the "Ended" finding says "The recurring job 'daily-reminder' has ended: it reached its 3 occurrences."

  Scenario: A job over its rate limit
    Given the current time is 2026-12-04T10:00:00Z
    And "send-sms" is limited to 2 executions per minute
    When "send-sms" is enqueued 3 times
    And I ask why "send-sms" did not run
    Then the diagnosis finds "RateLimit" and "NotDueYet"

  Scenario: No live node has the role a job requires
    Given "render-video" runs only on nodes with the role "gpu"
    When "render-video" is enqueued
    And I ask why "render-video" did not run
    Then the diagnosis finds "NoLiveNode"
    And the "NoLiveNode" finding says "'render-video' requires the role gpu, which no live node has."

  Scenario: No live node claims the queue of a job
    Given the only live node claims the queue "default"
    And "import-catalog" runs on the queue "bulk"
    When "import-catalog" is enqueued
    And I ask why "import-catalog" did not run
    Then the diagnosis finds "NoLiveNode"
    And the "NoLiveNode" finding says "'import-catalog' runs on the queue bulk, which no live node claims."

  Scenario: Ask about one execution
    Given the current time is 2026-12-04T10:00:00Z
    And "send-sms" is limited to 2 executions per minute
    When "send-sms" is enqueued 3 times
    And I ask why the waiting "send-sms" execution did not run
    Then the diagnosis is about that execution and finds "RateLimit" and "NotDueYet"

  Scenario: Ask an agent's question through MCP
    Given the agent paused "nightly-report" through MCP
    When the agent calls "diagnose_job" for "nightly-report"
    Then the response lists the finding "Paused"

  Scenario: See why a job does not run on its page
    Given "nightly-report" runs with cron "0 2 * * *"
    When I pause "nightly-report"
    And an operator opens the page of "nightly-report"
    Then the page explains "The recurring job 'nightly-report' is paused by code since 2026-12-04T10:00:00Z: its occurrences create no execution until it is resumed."
