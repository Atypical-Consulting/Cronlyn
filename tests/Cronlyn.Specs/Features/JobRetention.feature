@v1
Feature: Retention per job type
  As an operator whose app runs tens of thousands of short jobs a night next to a few important ones
  I want each job type to keep its finished executions for a period of its own
  So that the storage stays small without losing the history that matters

  # Scenarios run the engine on in-memory storage with FakeTimeProvider and the daily cleanup.

  Scenario: A job type keeps its finished executions for its own retention
    Given a retention of 30 days for finished executions
    And "check-adr" keeps its finished executions for 2 days
    And "check-adr" and "nightly-scan" each succeeded on 2026-12-01T02:00:00Z
    When the clock reaches 2026-12-04T03:00:00Z and the daily cleanup runs
    Then the execution of "check-adr" is deleted
    And the execution of "nightly-scan" is kept

  Scenario: A job type may keep its executions longer than the default
    Given a retention of 30 days for finished executions
    And "audit-export" keeps its finished executions for 90 days
    And "audit-export" succeeded on 2026-12-01T02:00:00Z
    When the clock reaches 2027-01-05T03:00:00Z and the daily cleanup runs
    Then the execution of "audit-export" is kept

  Scenario: Dead-lettered executions are kept whatever the retention
    Given "check-adr" keeps its finished executions for 2 days
    And "check-adr" was dead-lettered on 2026-12-01T02:00:00Z
    When the clock reaches 2026-12-11T03:00:00Z and the daily cleanup runs
    Then the execution of "check-adr" is kept

  Scenario: A retention of zero stops the app at startup
    Given "check-adr" keeps its finished executions for 0 days
    When the app starts
    Then startup fails with the message "check-adr: Retention must be more than zero"
