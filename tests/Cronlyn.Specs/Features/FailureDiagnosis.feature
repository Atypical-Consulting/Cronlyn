@v1 @ai
Feature: Failure diagnosis
  As an operator or an agent
  I want a short explanation of why a job failed
  So that I can fix it faster

  # The LLM scenario runs against a fake IChatClient that returns a scripted explanation.

  Scenario: Explain a failed job with an LLM
    Given an IChatClient is registered for the model alias "default"
    And "sync-invoices" failed 5 times with a SqlException timeout
    When I call "explain_failure" for that job
    Then the response contains a summary, the probable cause and suggested fixes
    And it references the attempts and log lines it is based on

  Scenario: Diagnose without an LLM
    Given no IChatClient is configured
    And "sync-invoices" failed 5 times with a SqlException timeout
    When I call "explain_failure" for that job
    Then the response contains a summary, the probable cause and suggested fixes
    And it contains the errors grouped by type, the first and last failure and the retry history

  Scenario Outline: Remove secrets before logs leave Cronlyn
    Given the execution logs contain a connection string with a password
    When the logs are <destination>
    Then the password is replaced by "[REDACTED]"

    Examples:
      | destination                         |
      | sent to the model for a diagnosis   |
      | returned by "get_execution_logs"    |
