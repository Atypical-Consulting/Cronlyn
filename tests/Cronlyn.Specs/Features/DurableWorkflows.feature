@v2 @ai
Feature: Durable workflows
  As a developer building long-running or agentic processes
  I want each step's result to be persisted
  So that a crash never repeats completed work

  Scenario: Resume a workflow after a crash without repeating steps
    Given a workflow with steps "fetch", "summarize" and "publish"
    And "fetch" and "summarize" have completed
    When the process crashes and restarts
    Then the workflow resumes at "publish"
    And "fetch" and "summarize" are not executed again

  Scenario: Wait for human approval
    Given a workflow step "await-approval" with a timeout of 72 hours
    When the workflow reaches that step
    Then the workflow state is "WaitingForApproval"
    And it does not occupy a worker while it waits
    And an approval link is available from code, the dashboard and the MCP server

  Scenario: Continue after approval
    Given the workflow is waiting for approval
    When an authorized user approves with the comment "OK to publish"
    Then the next step receives the approval decision and comment

  Scenario: Continue after a rejection
    Given the workflow is waiting for approval
    When an authorized user rejects with the comment "Not this week"
    Then the next step receives the rejection and comment
    And the workflow records "Rejected"

  Scenario: Refuse an approval from an unauthorized user
    Given the workflow is waiting for approval
    When a user without the approval permission approves
    Then the approval is refused
    And the workflow state is "WaitingForApproval"

  Scenario: Expire an unanswered approval
    Given a workflow step "await-approval" with a timeout of 72 hours
    And the workflow is waiting for approval
    When the clock advances by 72 hours with no answer
    Then the timeout branch runs
    And the workflow records "ApprovalExpired"

  Scenario: Wait for an external event
    Given a workflow step waits for event "payment-confirmed" with correlation id "order-981"
    When an event "payment-confirmed" with correlation id "order-981" is published
    Then the workflow resumes with the event payload
