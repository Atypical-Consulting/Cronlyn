@v1
Feature: Batch enqueue
  As a developer or a script that creates many jobs at once
  I want to enqueue a batch of jobs in one call, all or nothing
  So that a large import costs one round trip and never stops halfway

  # Runs in process against the in-memory storage, and over HTTP against the API hosted in a TestServer.
  # Time is a FakeTimeProvider set to 2026-12-05T09:00:00Z.

  Background:
    Given the job types "import-order" with the payload schema {"orderId": "integer"} and "send-report" are registered
    Given the job types "import-order" and "send-report" are exposed

  Scenario: Enqueue several jobs in one call, in process
    When the application calls EnqueueManyAsync with "import-order" {"orderId": 981}, "import-order" {"orderId": 982} and "send-report" {} at "2026-12-07T08:00:00Z"
    Then it gets 3 job ids, in that order
    And the job "import-order" with the payload {"orderId": 981} is "Enqueued"
    And the job "import-order" with the payload {"orderId": 982} is "Enqueued"
    And the job "send-report" is "Scheduled" for "2026-12-07T08:00:00Z"

  Scenario: One invalid job refuses the whole batch, in process
    When the application calls EnqueueManyAsync with "import-order" {"orderId": 981}, "import-order" {"orderId": 982} and "import-order" {"orderId": "x"}
    Then the call fails with the code "CRN-INVALID-REQUEST" and a message starting with "jobs[2]:"
    And 0 jobs are stored

  Scenario: A batch request for a job class that takes no payload, in process
    And the job class RebuildIndexJob, which takes no payload, is registered as "rebuild-index"
    When the application builds JobRequest.Create<RebuildIndexJob>(runAt: "2026-12-07T08:00:00Z")
    Then the request's JobName is "RebuildIndexJob" until it is enqueued
    When the application calls EnqueueManyAsync with that request
    Then the job "rebuild-index" is "Scheduled" for "2026-12-07T08:00:00Z"

  Scenario: Enqueue a batch over HTTP
    And the API key "importer" is configured by its SHA-256 hash with "jobs:write, jobs:read"
    When a client sends POST "/cronlyn/api/v1/jobs/batch" with the key "importer" and the body {"jobs": [{"jobName": "import-order", "payload": {"orderId": 981}}, {"jobName": "import-order", "payload": {"orderId": 982}}, {"jobName": "send-report", "runAt": "2026-12-07T08:00:00Z"}]}
    Then the response is HTTP 201 with 3 jobs, each with "created" true, in request order
    And 3 jobs are stored

  Scenario: An invalid item refuses the batch and names its index
    And the API key "importer" is configured by its SHA-256 hash with "jobs:write"
    When a client sends POST "/cronlyn/api/v1/jobs/batch" with the key "importer" and the body {"jobs": [{"jobName": "import-order", "payload": {"orderId": 981}}, {"jobName": "import-order", "payload": {"orderId": 982}}, {"jobName": "import-order", "payload": {"orderId": "x"}}]}
    Then the response is HTTP 400 and the problem has the code "CRN-INVALID-REQUEST" and a detail starting with "jobs[2]:"
    And 0 jobs are stored

  Scenario: A job type that is not exposed refuses the batch
    And the job type "purge-tenant" is registered and not exposed
    And the API key "importer" is configured by its SHA-256 hash with "jobs:write"
    When a client sends POST "/cronlyn/api/v1/jobs/batch" with the key "importer" and the body {"jobs": [{"jobName": "import-order", "payload": {"orderId": 981}}, {"jobName": "purge-tenant"}]}
    Then the response is HTTP 403 and the problem has the code "CRN-JOB-NOT-EXPOSED" and a detail starting with "jobs[1]:"
    And 0 jobs are stored

  Scenario: A stored idempotency key answers the existing job
    And the API key "importer" is configured by its SHA-256 hash with "jobs:write"
    And the job "import-order" {"orderId": 981} was enqueued with the idempotency key "order-981"
    When a client sends POST "/cronlyn/api/v1/jobs/batch" with the key "importer" and the body {"jobs": [{"jobName": "import-order", "payload": {"orderId": 981}, "idempotencyKey": "order-981"}, {"jobName": "import-order", "payload": {"orderId": 982}, "idempotencyKey": "order-982"}]}
    Then the response is HTTP 201
    And the first job has the id of the job enqueued with "order-981" and "created" false
    And the second job has "created" true
    And 2 jobs are stored

  Scenario Outline: A batch holds between 1 and 1000 jobs
    And the API key "importer" is configured by its SHA-256 hash with "jobs:write"
    When a client sends POST "/cronlyn/api/v1/jobs/batch" with the key "importer" and <count> jobs "send-report"
    Then the response is HTTP <status>

    Examples:
      | count | status |
      | 0     | 400    |
      | 1     | 201    |
      | 1000  | 201    |
      | 1001  | 400    |

  Scenario: A batch is one change and one audit entry
    And the API key "importer" is configured by its SHA-256 hash with "jobs:write"
    And MaxChangesPerMinute is 2
    When a client sends POST "/cronlyn/api/v1/jobs/batch" with the key "importer" and 50 jobs "send-report"
    And a client sends POST "/cronlyn/api/v1/jobs/batch" with the key "importer" and 50 jobs "send-report"
    Then both responses are HTTP 201
    And the audit log has 2 entries with the actor "api-key:importer", the source "api" and the action "schedule_jobs", each listing 50 job ids
    When a client sends POST "/cronlyn/api/v1/jobs/batch" with the key "importer" and 1 job "send-report"
    Then the response is HTTP 429 and the problem has the code "CRN-RATE-LIMITED"

  Scenario: Simulate a batch before sending it
    And the API key "importer" is configured by its SHA-256 hash with "jobs:write"
    When a client sends POST "/cronlyn/api/v1/jobs/batch" with the key "importer" and the body {"dryRun": true, "jobs": [{"jobName": "send-report"}, {"jobName": "send-report"}]}
    Then the response is HTTP 200 with 2 jobs, each with "created" true
    And 0 jobs are stored

  Scenario: A client-mode application enqueues a batch in one request
    And an application in client mode that uses the API with the key "importer" holding "jobs:write"
    When it calls EnqueueManyAsync with 3 jobs "send-report"
    Then the API received exactly 1 request, POST "/cronlyn/api/v1/jobs/batch"
    And 3 jobs are stored

  Scenario: The OpenAPI document describes the batch route
    And the API key "reader" is configured by its SHA-256 hash with "jobs:read"
    When a client sends GET "/cronlyn/api/v1/openapi.json" with the key "reader"
    Then the document has the operation "schedule_jobs" on POST "/v1/jobs/batch"
