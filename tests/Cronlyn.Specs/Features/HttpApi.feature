@v1
Feature: HTTP API
  As an operator or an automation script
  I want the scheduler's operations over plain HTTP, with the same permissions, dry runs and audit as the dashboard and the MCP server
  So that any tool or language can operate Cronlyn without becoming a back door

  Scenario: Mapping the HTTP API without registering it says which call is missing
    Given an application that calls AddCronlyn without AddApi
    When it calls app.MapCronlynApi()
    Then startup fails with "The Cronlyn HTTP API is not registered: call cronlyn.AddApi() in AddCronlyn."

  Scenario: Reject unauthenticated API clients
    Given the HTTP API is mapped at "/cronlyn/api"
    When a client sends GET "/cronlyn/api/v1/jobs" without valid credentials
    Then the request is refused with HTTP 401

  Scenario: Retry a dead-lettered job with an API key
    Given the API key "ci-pipeline" is configured by its SHA-256 hash with "jobs:read, jobs:write"
    And "sync-invoices" is dead-lettered
    When a client sends POST "/cronlyn/api/v1/jobs/{id}/retry" for "sync-invoices" with the key "ci-pipeline" and the body {}
    Then the response is HTTP 200
    And a new attempt is enqueued
    And the audit log records the actor "api-key:ci-pipeline", the source "api" and the action "retry_job"

  Scenario: A refusal is a ProblemDetails carrying the Cronlyn error code
    Given the API key "read-only" is configured by its SHA-256 hash with "jobs:read"
    And "sync-invoices" is dead-lettered
    When a client sends POST "/cronlyn/api/v1/jobs/{id}/retry" for "sync-invoices" with the key "read-only" and the body {}
    Then the response is HTTP 403 with the content type "application/problem+json"
    And the problem has the code "CRN-FORBIDDEN", the type "https://cronlyn.dev/errors/CRN-FORBIDDEN" and a fix naming "jobs:write"
    And the refusal is recorded in the audit log

  Scenario Outline: Map each error code to its HTTP status
    Given the agent has the permission "jobs:write"
    When a client causes the error "<code>" through the HTTP API
    Then the response is HTTP <status> and the problem has the code "<code>"

    Examples:
      | code                 | status |
      | CRN-INVALID-REQUEST  | 400    |
      | CRN-BACKFILL-RANGE   | 400    |
      | CRN-FORBIDDEN        | 403    |
      | CRN-JOB-NOT-EXPOSED  | 403    |
      | CRN-NOT-FOUND        | 404    |
      | CRN-JOB-STATE        | 409    |
      | CRN-APPROVAL-INVALID | 409    |
      | CRN-RATE-LIMITED     | 429    |

  Scenario: The change cap is shared by MCP and the API
    Given the current time is 2026-12-04T10:00:00Z
    And the security allows 2 changes per minute per caller
    And the agent has the permission "jobs:write"
    When the agent calls "pause_queue" for the queue "emails" 2 times
    And the same caller sends POST "/cronlyn/api/v1/queues/emails/pause" with the body {}
    Then the response is HTTP 429 with a "Retry-After" header of 60 seconds
    And the problem has the code "CRN-RATE-LIMITED"

  Scenario: Approval required on MCP is required on the API too
    Given the security requires approval for the action "Delete"
    And the agent has the permission "jobs:delete"
    And "nightly-report" has an execution
    When the agent sends DELETE "/cronlyn/api/v1/jobs/{id}" for "nightly-report"
    Then the response is HTTP 202 with an approval request id
    And the execution is still stored
    When a user approves the request and the agent sends the same request with the approval request id
    Then the execution is no longer stored

  Scenario: Reject a body member the route does not declare
    Given 3 "send-newsletter" jobs are enqueued
    And the agent has the permission "jobs:write"
    When a client sends POST "/cronlyn/api/v1/jobs/cancel" with the body {"jobNmae":"send-newsletter"}
    Then the response is HTTP 400 and the problem has the code "CRN-INVALID-REQUEST"
    And the 3 jobs are still enqueued

  Scenario: Reject a mutation that is not sent as JSON
    Given the agent has the permission "jobs:write"
    And "sync-invoices" is dead-lettered
    When a client sends POST "/cronlyn/api/v1/jobs/{id}/retry" for "sync-invoices" as a form
    Then the response is HTTP 415
    And "sync-invoices" is still dead-lettered

  Scenario: Simulate a bulk cancel before running it
    Given 3 "send-newsletter" jobs are enqueued
    And the agent has the permission "jobs:write"
    When a client sends POST "/cronlyn/api/v1/jobs/cancel" with the body {"jobName":"send-newsletter","dryRun":true}
    Then the response lists the 3 jobs that would be cancelled and no next cursor
    And the 3 jobs are still enqueued
    When a client sends POST "/cronlyn/api/v1/jobs/cancel" with the body {"jobName":"send-newsletter"}
    Then the 3 jobs are cancelled

  Scenario: Page through jobs with a cursor
    Given there are 120 "import-catalog" executions
    When a client sends GET "/cronlyn/api/v1/jobs?jobName=import-catalog"
    Then the response has 50 items and a next cursor
    When the client follows the cursor to the last page
    Then it has read the 120 executions once each, newest first

  Scenario: Wait for a job's outcome
    Given "generate-report" is enqueued and takes 10 seconds
    When a client sends GET "/cronlyn/api/v1/jobs/{id}?wait=30" for "generate-report"
    Then the response arrives once the job succeeds, with the state "Succeeded"

  Scenario: Describe the API in an OpenAPI document
    Given the HTTP API is mapped at "/cronlyn/api"
    When an authenticated client sends GET "/cronlyn/api/v1/openapi.json"
    Then the document lists every route of the API with its operation id
    And every operation id is unique
    And the operation ids include "list_jobs", "retry_job", "cancel_job", "update_job", "pause_queue", "resume_queue", "list_nodes" and "get_health"

  Scenario: A client-mode application enqueues through the API without storage access
    Given a worker application with the HTTP API, exposing "generate-pdf"
    And a client application configured with AddCronlynClient and UseApi, holding an API key with "jobs:write"
    When the client enqueues "generate-pdf" with IJobScheduler
    Then the worker runs the job
    And the client has no storage configured
    And the audit log records the client's key as the actor

  Scenario: The remote client reports an approval the server requires
    Given the security requires approval for the action "Retry"
    And a client application configured with AddCronlynClient and UseApi, holding an API key with "jobs:write"
    And "sync-invoices" is dead-lettered
    When the client retries "sync-invoices" with IJobScheduler
    Then a CronlynException is thrown with code "CRN-APPROVAL-REQUIRED" and the approval request id
    And "sync-invoices" is still dead-lettered

  Scenario: Mapping the HTTP API in an application that uses a remote API fails at startup
    Given a client application configured with AddCronlynClient and UseApi
    When it calls app.MapCronlynApi()
    Then startup fails with "MapCronlynApi needs storage: this application sends its jobs to another Cronlyn API with UseApi."

  Scenario: The remote client raises the server's errors as CronlynException
    Given a client application configured with AddCronlynClient and UseApi, holding an API key with "jobs:write"
    When the client enqueues "charge-order", which the server does not expose
    Then a CronlynException is thrown with code "CRN-JOB-NOT-EXPOSED"
