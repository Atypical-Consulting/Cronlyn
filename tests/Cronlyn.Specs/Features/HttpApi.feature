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
      | code                   | status |
      | CRN-INVALID-REQUEST    | 400    |
      | CRN-BACKFILL-RANGE     | 400    |
      | CRN-FORBIDDEN          | 403    |
      | CRN-JOB-NOT-EXPOSED    | 403    |
      | CRN-NOT-FOUND          | 404    |
      | CRN-JOB-STATE          | 409    |
      | CRN-APPROVAL-INVALID   | 409    |
      | CRN-RECURRING-CONFLICT | 409    |
      | CRN-RECURRING-DECLARED | 409    |
      | CRN-SCHED-INVALID      | 400    |
      | CRN-RATE-LIMITED       | 429    |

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

  Scenario: Find jobs by tag over HTTP
    Given these jobs:
      | job          | tags      |
      | charge-order | order=981 |
      | charge-order | order=982 |
    When a client sends GET "/cronlyn/api/v1/jobs?tag=order:981"
    Then exactly 1 item is returned, the "charge-order" job tagged "order" = "981"

  Scenario: Refuse a tag filter that is not key:value
    When a client sends GET "/cronlyn/api/v1/jobs?tag=order"
    Then the response is HTTP 400 and the problem has the code "CRN-INVALID-REQUEST"

  Scenario: Enqueue a tagged job and replay it by tag
    Given the agent has "jobs:read" and "jobs:write"
    And the job type "charge-order" is exposed to the HTTP API
    When a client sends POST "/cronlyn/api/v1/jobs" with the body {"jobName":"charge-order","tags":{"order":"981"}}
    Then the stored job carries the tag "order" = "981"
    When that job is dead-lettered
    And a client sends POST "/cronlyn/api/v1/jobs/retry" with the body {"tags":{"order":"981"}}
    Then 1 job is replayed

  Scenario: Read a job's tags and run report over HTTP
    Given an execution of "import-catalog" tagged "batch" = "2026-12-04" whose attempt 1 reported the summary "Imported 1200 rows, skipped 3" and the metrics "rows" = 1200 and "skipped" = 3
    When a client sends GET "/cronlyn/api/v1/jobs/{id}" for "import-catalog"
    Then the result has the tags { "batch": "2026-12-04" }
    And its attempt 1 has the summary "Imported 1200 rows, skipped 3" and the metrics { "rows": 1200, "skipped": 3 }

  Scenario: Read what needs attention, failing jobs first
    Given "sync-invoices" has 2 dead-lettered jobs
    And the queue "emails" is paused with the reason "Mail provider outage"
    When a client sends GET "/cronlyn/api/v1/health"
    Then the status is "Unhealthy"
    And the items are, in this order:
      | kind         | target        | message contains           |
      | Failing      | sync-invoices | sync-invoices is failing   |
      | DeadLettered | sync-invoices | 2 dead-lettered jobs       |
      | QueuePaused  | emails        | Mail provider outage       |

  Scenario: Create a recurring job with PUT, then send it unchanged and changed
    Given the agent has "jobs:read" and "jobs:write"
    And the job type "send-reminder" is exposed to the HTTP API
    When a client sends PUT "/cronlyn/api/v1/recurring-jobs/reminder-42" with the body {"jobName":"send-reminder","schedule":{"interval":"00:45:00"},"payload":{"userId":42}}
    Then the response is HTTP 201 with the change "created"
    And the recurring job "reminder-42" is stored for "send-reminder" with the schedule {"interval":"00:45:00"} and the payload {"userId":42}
    When a client sends PUT "/cronlyn/api/v1/recurring-jobs/reminder-42" with the body {"jobName":"send-reminder","schedule":{"interval":"00:45:00"},"payload":{"userId":42}}
    Then the response is HTTP 200 with the change "unchanged"
    When a client sends PUT "/cronlyn/api/v1/recurring-jobs/reminder-42" with the body {"jobName":"send-reminder","schedule":{"cron":"0 9 * * *"},"payload":{"userId":42}}
    Then the response is HTTP 200 with the change "updated"
    And the recurring job "reminder-42" is stored for "send-reminder" with the schedule {"cron":"0 9 * * *"} and the payload {"userId":42}

  Scenario: List the recurring jobs of a job type, a page at a time
    Given the current time is 2026-12-04T10:00:00Z
    And the recurring job "sync-customer-1" runs "sync-customer" with cron "0 6 * * *"
    And the recurring job "sync-customer-2" runs "sync-customer" with cron "0 7 * * *"
    And the recurring job "sync-customer-3" runs "sync-customer" with cron "0 8 * * *"
    And the recurring job "nightly-report-eu" runs "nightly-report" with cron "0 2 * * *"
    When a client sends GET "/cronlyn/api/v1/recurring-jobs?jobName=sync-customer&limit=2"
    Then the response lists the recurring jobs "sync-customer-1" and "sync-customer-2", and a next cursor
    When the client follows the cursor to the last page of recurring jobs
    Then it has read these recurring jobs once each, in this order:
      | name            | job           | schedule             | source  | next due             |
      | sync-customer-1 | sync-customer | {"cron":"0 6 * * *"} | Runtime | 2026-12-05T06:00:00Z |
      | sync-customer-2 | sync-customer | {"cron":"0 7 * * *"} | Runtime | 2026-12-05T07:00:00Z |
      | sync-customer-3 | sync-customer | {"cron":"0 8 * * *"} | Runtime | 2026-12-05T08:00:00Z |

  Scenario: Read one recurring job, paused with its reason
    Given the current time is 2026-12-04T10:00:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    And the recurring job "sync-customer-42" is paused with the reason "Customer offboarding"
    When a client sends GET "/cronlyn/api/v1/recurring-jobs/sync-customer-42"
    Then the response is HTTP 200
    And the response is the recurring job "sync-customer-42" of "sync-customer" with the cron "0 6 * * *", the source "Runtime", next due at 2026-12-05T06:00:00Z, paused with the reason "Customer offboarding"
    When a client sends GET "/cronlyn/api/v1/recurring-jobs/sync-customer-99"
    Then the response is HTTP 404 and the problem has the code "CRN-NOT-FOUND"

  Scenario: Remove a recurring job added at runtime, after a dry run
    Given the agent has "jobs:read" and "jobs:write"
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    When a client sends DELETE "/cronlyn/api/v1/recurring-jobs/sync-customer-42?dryRun=true"
    Then the response is HTTP 200
    And "sync-customer-42" is still stored as a recurring job
    When a client sends DELETE "/cronlyn/api/v1/recurring-jobs/sync-customer-42"
    Then the response is HTTP 200
    And "sync-customer-42" is removed from the recurring jobs
    When a client sends DELETE "/cronlyn/api/v1/recurring-jobs/sync-customer-42"
    Then the response is HTTP 404 and the problem has the code "CRN-NOT-FOUND"

  Scenario: A recurring job declared in code cannot be removed over HTTP
    Given the agent has "jobs:read" and "jobs:write"
    And "nightly-report" runs with cron "0 2 * * *"
    When a client sends DELETE "/cronlyn/api/v1/recurring-jobs/nightly-report"
    Then the response is HTTP 409 and the problem has the code "CRN-RECURRING-DECLARED"
    And "nightly-report" is still stored as a recurring job

  Scenario: Pause and resume a recurring job by its name
    Given the agent has "jobs:read" and "jobs:write"
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    And the recurring job "sync-customer-43" runs "sync-customer" with cron "0 6 * * *"
    When a client sends POST "/cronlyn/api/v1/recurring-jobs/sync-customer-42/pause" with the body {"reason":"Customer offboarding"}
    Then the response is HTTP 200
    And the recurring job "sync-customer-42" is paused with the reason "Customer offboarding" and "sync-customer-43" is not paused
    When a client sends POST "/cronlyn/api/v1/recurring-jobs/sync-customer-42/resume" with the body {}
    Then the recurring jobs "sync-customer-42" and "sync-customer-43" are not paused

  Scenario: Preview the occurrences a schedule leaves after its calendars
    Given the current time is 2026-12-23T12:00:00Z
    And the calendar "be-holidays" blocks 2026-12-25 and 2027-01-01
    And "send-reminder" is registered
    When a client sends POST "/cronlyn/api/v1/recurring-jobs/reminder-42/preview" with the body {"jobName":"send-reminder","schedule":{"cron":"0 9 * * *","skipOn":"be-holidays"},"count":5}
    Then the response is HTTP 200
    And the response lists the next occurrences 2026-12-24T09:00:00Z, 2026-12-26T09:00:00Z, 2026-12-27T09:00:00Z, 2026-12-28T09:00:00Z and 2026-12-29T09:00:00Z

  Scenario: Wait for a job's outcome
    Given "generate-report" is enqueued and takes 10 seconds
    When a client sends GET "/cronlyn/api/v1/jobs/{id}?wait=30" for "generate-report"
    Then the response arrives once the job succeeds, with the state "Succeeded"

  Scenario: Describe the API in an OpenAPI document
    Given the HTTP API is mapped at "/cronlyn/api"
    When an authenticated client sends GET "/cronlyn/api/v1/openapi.json"
    Then the document lists every route of the API with its operation id
    And every operation id is unique
    And the operation ids include "list_jobs", "retry_job", "cancel_job", "update_job", "pause_queue", "resume_queue", "list_nodes", "get_health", "list_recurring_jobs", "get_recurring_job", "schedule_recurring_job", "remove_recurring_job" and "preview_recurring_job"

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

  Scenario: The remote client sends tags and filters by them
    Given a worker application with the HTTP API, exposing "charge-order"
    And a client application configured with AddCronlynClient and UseApi, holding an API key with "jobs:read, jobs:write"
    When the client enqueues "charge-order" tagged "order" = "981" with IJobScheduler
    And the client queries the jobs tagged "order" = "981" with IJobScheduler
    Then the client finds that job only, tagged "order" = "981"

  Scenario: The remote client manages recurring jobs through the API
    Given the current time is 2026-12-04T10:00:00Z
    And a worker application with the HTTP API, exposing "sync-customer"
    And a client application configured with AddCronlynClient and UseApi, holding an API key with "jobs:read, jobs:write"
    When the client adds the recurring job "sync-customer-42" for "sync-customer" with cron "0 6 * * *" and the payload {"customerId":42} with IJobScheduler
    Then the client is told "Created"
    And the client reads the recurring job "sync-customer-42" of "sync-customer" with the cron "0 6 * * *", next due at 2026-12-05T06:00:00Z and the payload {"customerId":42}
    And the client lists the recurring jobs of "sync-customer" and finds "sync-customer-42" only
    And the client previews the next 3 occurrences of "sync-customer-42": 2026-12-05T06:00:00Z, 2026-12-06T06:00:00Z and 2026-12-07T06:00:00Z
    And the client previews the cron "0 9 * * *" for "sync-customer-42": 2026-12-05T09:00:00Z, 2026-12-06T09:00:00Z and 2026-12-07T09:00:00Z
    When the client adds the recurring job "sync-customer-42" for "sync-customer" with cron "0 6 * * *" and the payload {"customerId":42} with IJobScheduler
    Then the client is told "Unchanged"
    When the client removes the recurring job "sync-customer-42" with IJobScheduler
    Then the client is told true
    And "sync-customer-42" is removed from the recurring jobs
    When the client removes the recurring job "sync-customer-42" with IJobScheduler
    Then the client is told false
    And the client reads no recurring job "sync-customer-42"

  Scenario: The remote client raises the server's recurring job errors as CronlynException
    Given a worker application with the HTTP API, exposing "generate-report"
    And the recurring job "customer-42" runs "send-reminder" with cron "0 6 * * *"
    And a client application configured with AddCronlynClient and UseApi, holding an API key with "jobs:write"
    When the client adds the recurring job "customer-42" for "generate-report" with cron "0 6 * * *" with IJobScheduler
    Then a CronlynException is thrown with code "CRN-RECURRING-CONFLICT"
