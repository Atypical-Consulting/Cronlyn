@v1 @ai
Feature: MCP server
  As an AI agent connected to Cronlyn
  I want to inspect and operate the scheduler through MCP tools
  So that I can help operators without custom integration code

  Scenario: List the available tools
    Given the MCP endpoint is mapped at "/cronlyn/mcp"
    When an MCP client lists the tools
    Then the tools include "list_jobs", "get_job", "get_execution_logs", "schedule_job", "retry_job", "pause_job", "delete_job" and "explain_failure"
    And each tool has a JSON schema for its input and its output

  Scenario: Read-only access by default
    Given the MCP server is configured with default permissions
    When the agent calls "retry_job"
    Then the call is refused with code "CRN-MCP-FORBIDDEN"
    And the error names the permission "jobs:write"

  Scenario: Reject unauthenticated MCP clients
    Given the MCP endpoint is mapped at "/cronlyn/mcp"
    When a client sends an MCP request without valid credentials
    Then the request is refused with HTTP 401

  Scenario: Simulate an action before running it
    Given the agent has the permission "jobs:write"
    When the agent calls "schedule_job" for "send-reminder" with the cron "0 9 * * 1-5" and dryRun=true
    Then nothing is scheduled
    And the response lists the next 5 occurrences and the validation result

  @v2
  Scenario: Require human approval for destructive actions
    Given the policy requires approval for "delete_job"
    And the agent has the permission "jobs:delete"
    When the agent calls "delete_job" for "nightly-report"
    Then the job is not deleted
    And an approval request is created and shown in the dashboard
    And the tool returns the approval request id

  Scenario: Only expose allowed job types
    Given the MCP server exposes job types "send-reminder" and "generate-report" only
    And the agent has the permission "jobs:write"
    When the agent calls "schedule_job" for "charge-order"
    Then the call is refused with code "CRN-MCP-JOB-NOT-EXPOSED"

  Scenario: Audit every agent action
    Given the agent has the permission "jobs:write"
    When the agent calls "pause_job" for "nightly-report"
    Then the audit log records the authenticated caller's identity, the tool, the arguments and the result

  Scenario: Read one job in full
    Given "sync-invoices" is dead-lettered after 2 attempts
    When the agent calls "get_job" for "sync-invoices"
    Then the response has the state "DeadLettered" and 2 attempts, each with its exception

  Scenario: Page through long execution logs
    Given the execution of "import-catalog" wrote 120 log lines
    When the agent calls "get_execution_logs" for "import-catalog"
    Then at most 50 log lines are returned with a cursor for the next page
    When the agent follows the cursor to the last page
    Then the agent has read the 120 lines once each, oldest first

  Scenario: Keep responses small for the agent's context window
    Given there are 50000 jobs
    When the agent calls "list_jobs"
    Then at most 50 items are returned with a cursor for the next page
    And each item contains only the job id, name, state and next run time
