@v1 @infra
Feature: Event stream on Redis storage
  As an operator whose Cronlyn cluster stores its jobs in Redis
  I want the HTTP event stream to work on Redis storage as it does on the others
  So that the storage I chose does not decide whether I can follow jobs live

  # Runs against a real Redis in a Testcontainers container, shared by node "api" (which hosts the API in a TestServer) and node "worker".
  # Time is a FakeTimeProvider set to 2026-12-05T09:00:00Z; the change reader runs every second of fake time.

  Background:
    Given the storage of nodes "api" and "worker" is the same Redis
    Given the HTTP API is mapped at "/cronlyn/api" on node "api"
    Given the API key "watcher" is configured by its SHA-256 hash with "jobs:read"

  Scenario: Follow a job run by another node on Redis
    And the job "import-order" takes 2 seconds and succeeds
    And a client follows GET "/cronlyn/api/v1/events?jobName=import-order" with the key "watcher"
    When the job "import-order" is enqueued and node "worker" runs it
    Then the stream has received 2 events "job", in order: "Started" with attempt 1, then "Succeeded" with attempt 1

  Scenario: Follow retries until the job is dead-lettered on Redis
    And the job "sync-invoices" throws "TimeoutException" on every attempt and retries 1 time after 10 seconds
    And a client follows GET "/cronlyn/api/v1/events?jobName=sync-invoices" with the key "watcher"
    When the job "sync-invoices" is enqueued and node "worker" runs every attempt
    Then the stream has received 4 events "job", in order: "Started", "RetryScheduled", "Started", "DeadLettered"

  Scenario: Follow a job cancelled before it starts on Redis
    And the job "send-report" is scheduled for "2026-12-05T10:00:00Z"
    And a client follows GET "/cronlyn/api/v1/events?jobName=send-report" with the key "watcher"
    When the job "send-report" is cancelled
    Then the stream has received 1 event "job": "Cancelled" with attempt 0

  Scenario: Resume after a disconnect on Redis
    And the job "import-order" takes 10 seconds and succeeds
    And a client follows GET "/cronlyn/api/v1/events?jobName=import-order" with the key "watcher"
    And the job "import-order" is enqueued and node "worker" starts it
    And the stream has received 1 event "job": "Started"
    And the client disconnects
    When the job "import-order" succeeds while no client is connected
    And the client follows GET "/cronlyn/api/v1/events?jobName=import-order" again with the header "Last-Event-ID" set to the id of the "Started" event
    Then the stream has received 1 event "job": "Succeeded"

  Scenario: The change index is trimmed with the jobs it describes
    And the job retention is 1 day
    And the job "import-order" succeeded at "2026-12-03T09:00:00Z"
    When the retention cleanup runs
    Then the Redis change index holds no entry for that job
