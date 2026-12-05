@v1
Feature: Event stream
  As an operator, a script or an internal tool following jobs
  I want the job state changes of the whole cluster pushed over HTTP as Server-Sent Events
  So that I follow jobs live without polling and resume after a disconnect without losing a change

  # The API is hosted in a TestServer on node "api"; node "worker" shares the same in-memory storage and runs the jobs.
  # Time is a FakeTimeProvider set to 2026-12-05T09:00:00Z; the change reader runs every second of fake time.

  Background:
    Given the HTTP API is mapped at "/cronlyn/api" on node "api"
    Given node "worker" shares the storage of node "api"
    Given the API key "watcher" is configured by its SHA-256 hash with "jobs:read"

  Scenario: Reject unauthenticated stream clients
    When a client opens GET "/cronlyn/api/v1/events" without valid credentials
    Then the request is refused with HTTP 401

  Scenario: A caller without jobs:read cannot open the stream
    And the API key "writer" is configured by its SHA-256 hash with "jobs:write"
    When a client opens GET "/cronlyn/api/v1/events" with the key "writer"
    Then the response is HTTP 403 and the problem has the code "CRN-FORBIDDEN" and a fix naming "jobs:read"

  Scenario: Follow a job run by another node, from start to success
    And the job "import-order" takes 2 seconds and succeeds
    And a client follows GET "/cronlyn/api/v1/events?jobName=import-order" with the key "watcher"
    When the job "import-order" is enqueued with the tag "order" "981" and node "worker" runs it
    Then the response has the content type "text/event-stream"
    And the stream has received 2 events "job", in order: "Started" with attempt 1, then "Succeeded" with attempt 1 and the outcome "Succeeded"
    And each event carries the job id, the job name "import-order", the queue "default" and the tag "order" "981"
    And each event has an id

  Scenario: Follow retries until the job is dead-lettered
    And the job "sync-invoices" throws "TimeoutException" on every attempt and retries 1 time after 10 seconds
    And a client follows GET "/cronlyn/api/v1/events?jobName=sync-invoices" with the key "watcher"
    When the job "sync-invoices" is enqueued and node "worker" runs every attempt
    Then the stream has received 4 events "job", in order: "Started" with attempt 1, "RetryScheduled" with attempt 1 and the next attempt at "2026-12-05T09:00:10Z", "Started" with attempt 2, "DeadLettered" with attempt 2 and the exception type "System.TimeoutException"

  Scenario: Follow a job cancelled before it starts
    And the job "send-report" is scheduled for "2026-12-05T10:00:00Z"
    And a client follows GET "/cronlyn/api/v1/events?jobName=send-report" with the key "watcher"
    When the job "send-report" is cancelled
    Then the stream has received 1 event "job": "Cancelled" with attempt 0

  Scenario: Follow a job whose time-to-live runs out
    And the queue "reports" is paused
    And the job "send-report" is enqueued in the queue "reports" with a time-to-live of 30 seconds
    And a client follows GET "/cronlyn/api/v1/events?queue=reports" with the key "watcher"
    When 31 seconds pass
    Then the stream has received 1 event "job": "Expired" with attempt 0

  Scenario Outline: Filter the stream
    And the jobs "import-order" in the queue "imports" with the tag "order" "981" for the tenant "acme", and "send-report" in the queue "default" for the tenant "globex", both succeed
    And a client follows GET "/cronlyn/api/v1/events?<filter>" with the key "watcher"
    When both jobs are enqueued and node "worker" runs them
    Then the stream has received events only for the job "<job>"

    Examples:
      | filter                  | job          |
      | jobName=send-report     | send-report  |
      | queue=imports           | import-order |
      | tenant=globex           | send-report  |
      | tag=order:981           | import-order |

  Scenario: Refuse an event stream tag filter that is not key:value
    When a client opens GET "/cronlyn/api/v1/events?tag=order" with the key "watcher"
    Then the response is HTTP 400 and the problem has the code "CRN-INVALID-REQUEST"

  Scenario: An Authorize rule hides the jobs of another tenant
    And an Authorize rule lets the key "watcher" see only the tenant "acme"
    And the jobs "import-order" for the tenant "acme" and "import-order" for the tenant "globex" succeed
    And a client follows GET "/cronlyn/api/v1/events?jobName=import-order" with the key "watcher"
    When both jobs are enqueued and node "worker" runs them
    Then the stream has received 2 events "job", both for the tenant "acme"

  Scenario: A new stream starts now, without history
    And the job "import-order" succeeded at "2026-12-05T08:59:00Z"
    When a client follows GET "/cronlyn/api/v1/events?jobName=import-order" with the key "watcher" for 5 seconds
    Then the stream has received 0 events "job"

  Scenario: Resume after a disconnect without losing or repeating a change
    And the job "import-order" takes 10 seconds and succeeds
    And a client follows GET "/cronlyn/api/v1/events?jobName=import-order" with the key "watcher"
    And the job "import-order" is enqueued and node "worker" starts it
    And the stream has received 1 event "job": "Started"
    And the client disconnects
    When the job "import-order" succeeds while no client is connected
    And the client follows GET "/cronlyn/api/v1/events?jobName=import-order" again with the header "Last-Event-ID" set to the id of the "Started" event
    Then the stream has received 1 event "job": "Succeeded"

  Scenario: Resume with the after query parameter
    And the job "import-order" was enqueued and succeeded while a client followed and read the "Started" event
    When a client follows GET "/cronlyn/api/v1/events?jobName=import-order&after={id of the Started event}" with the key "watcher"
    Then the stream has received 1 event "job": "Succeeded"

  Scenario: A dead-lettered attempt keeps its event after the job is retried by hand
    And the job "sync-invoices" throws "TimeoutException" on every attempt and retries 0 times after 10 seconds
    And the job "sync-invoices" was enqueued and dead-lettered while a client followed and read the "DeadLettered" event
    And the job "sync-invoices" is retried by hand and node "worker" runs it again
    When a client follows GET "/cronlyn/api/v1/events?jobName=sync-invoices&after={id of the Started event}" with the key "watcher"
    Then the stream has received 3 events "job", in order: "DeadLettered" with attempt 1 and the exception type "System.TimeoutException", "Started" with attempt 2, "DeadLettered" with attempt 2 and the exception type "System.TimeoutException"

  Scenario: Refuse a malformed resume cursor
    When a client opens GET "/cronlyn/api/v1/events" with the key "watcher" and the header "Last-Event-ID" "not-a-cursor"
    Then the response is HTTP 400 and the problem has the code "CRN-INVALID-REQUEST"

  Scenario: A change written by a node whose clock lags still arrives once
    And the clock of node "worker" is 3 seconds behind the clock of node "api"
    And the job "import-order" succeeds at once
    And a client follows GET "/cronlyn/api/v1/events?jobName=import-order" with the key "watcher"
    When the job "import-order" is enqueued and node "worker" runs it
    And 10 seconds pass
    Then the stream has received 2 events "job", in order: "Started", then "Succeeded"

  Scenario: Keep an idle stream open with a ping every 15 seconds
    And a client follows GET "/cronlyn/api/v1/events" with the key "watcher"
    When 31 seconds pass with no job change
    Then the stream has received 2 comment lines ": ping"

  Scenario: Every stream on a node shares one storage read a second
    And 20 clients follow GET "/cronlyn/api/v1/events" with the key "watcher"
    When 10 seconds pass
    Then node "api" has read the storage changes 10 times

  Scenario: The OpenAPI document describes the event stream
    When a client sends GET "/cronlyn/api/v1/openapi.json" with the key "watcher"
    Then the document has the operation "stream_events" on GET "/v1/events" with the response content type "text/event-stream"
