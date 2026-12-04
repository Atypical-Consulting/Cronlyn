@v1
Feature: Dashboard
  As an operator
  I want a real-time web dashboard
  So that I can see and act on jobs without writing code

  Scenario: See live job activity
    Given the dashboard is mapped at "/cronlyn"
    When a job starts, succeeds or fails
    Then the dashboard shows the new state without a page reload

  Scenario: See an execution's logs and progress
    Given "import-catalog" logs through ILogger and reports 40% progress
    When an operator opens the running execution
    Then its log lines and its progress appear live

  Scenario: Retry a dead-lettered job from the dashboard
    Given "sync-invoices" is dead-lettered
    When an operator clicks "Retry"
    Then a new attempt is enqueued
    And the action is recorded in the audit log with the operator's identity

  Scenario: Explain a failed job from the dashboard
    Given "sync-invoices" is dead-lettered
    When an operator clicks "Explain"
    Then the page shows a summary, the probable cause and suggested fixes

  Scenario: Protect the dashboard with the application's authorization
    Given the dashboard requires the policy "CronlynAdmin"
    When an anonymous user opens "/cronlyn"
    Then access is denied

  Scenario: Deny remote access when no policy is configured
    Given no authorization policy is configured for the dashboard
    When a request to "/cronlyn" comes from a non-local address
    Then access is denied

  Scenario: Read-only role
    Given a user who meets the policy "CronlynViewer" but not "CronlynAdmin"
    When they open a job
    Then they can see its history
    But the "Retry", "Cancel", "Delete", "Trigger", "Pause", "Resume" and "Change schedule" actions are hidden
    And calling those actions directly on the server is refused

  @v2
  Scenario: Approve an agent's approval request from the dashboard
    Given an approval request for "delete_job" on "nightly-report" is pending
    When an approver opens it and clicks "Approve" with the comment "OK"
    Then the request is approved with the approver's identity and the comment
