@v1
Feature: Result delivery
  As a developer integrating Cronlyn with other systems
  I want a job's result posted to another system's HTTP endpoint
  So that the delivery is retried, replayable and alerted like any job, without code of mine

  # The target is a named HttpClient whose primary handler is a fake endpoint; time is a FakeTimeProvider.

  Background:
    Given a named HTTP client "erp" with the base address "https://erp.example.test/" and a fake endpoint

  Scenario: Post a job's result as JSON once the job succeeds
    And the job "import-order" returns {"orderId": 981, "total": 42.5} and sends its result to "erp" at "api/orders"
    When the job "import-order" runs
    Then the job "import-order" is "Succeeded"
    And the "erp" endpoint has received 1 POST to "/api/orders" with the body {"orderId": 981, "total": 42.5}
    And that request has the header "Content-Type" "application/json; charset=utf-8"
    And that request has the header "Idempotency-Key" equal to the id of the "import-order:send" job

  Scenario: Post a null result as null
    And the job "import-order" returns null and sends its result to "erp" at "api/orders"
    When the job "import-order" runs
    Then the "erp" endpoint has received 1 POST to "/api/orders" with the body null

  Scenario: The delivery is a job of its own, linked to the job that produced the result
    And the job "import-order" returns {"orderId": 981} and sends its result to "erp" at "api/orders"
    And the job "import-order" is enqueued with the tag "order" "981" for the tenant "acme"
    When the job "import-order" runs
    Then a job "import-order:send" exists with the tag "cronlyn.source-job" set to the id of the "import-order" job
    And it carries the tag "order" "981" and the tenant "acme"

  Scenario: A job in a chain sends its result and continues the chain
    And a chain "import-order" then "notify-sales" enqueued with the tag "order" "981" for the tenant "acme", where "import-order" sends its result to "erp" at "api/orders"
    When "import-order" succeeds
    Then the jobs "notify-sales" and "import-order:send" exist, each with the tag "order" "981" and the tenant "acme"

  Scenario: Send nothing when the job fails
    And the job "import-order" throws on every attempt and sends its result to "erp" at "api/orders"
    When the job "import-order" is dead-lettered
    Then the "erp" endpoint has received no request
    And no job "import-order:send" exists

  Scenario: Retry a delivery the target refuses for a while, honouring Retry-After
    And the job "import-order" returns {"orderId": 981} and sends its result to "erp" at "api/orders"
    And the "erp" endpoint answers 503 with the header "Retry-After" "120", then 201
    When the job "import-order" runs
    Then the job "import-order:send" is "Scheduled" with its next attempt 120 seconds after the first
    When 120 seconds pass
    Then the job "import-order:send" is "Succeeded" after 2 attempts
    And both requests to "erp" carried the same "Idempotency-Key"

  Scenario Outline: A Retry-After waits at most an hour
    And the job "import-order" returns {"orderId": 981} and sends its result to "erp" at "api/orders"
    And the "erp" endpoint answers 503 with the header "Retry-After" "<retry after>", then 201
    When the job "import-order" runs
    Then the job "import-order:send" is "Scheduled" with its next attempt 3600 seconds after the first
    When 3600 seconds pass
    Then the job "import-order:send" is "Succeeded" after 2 attempts

    Examples:
      | retry after                   |
      | 3600                          |
      | 31536000                      |
      | Fri, 01 Jan 2100 00:00:00 GMT |

  Scenario Outline: A failure that may pass is retried with the job's retry policy
    And the job "import-order" returns {"orderId": 981}, retries 3 times and sends its result to "erp" at "api/orders"
    And the "erp" endpoint <fails> on every request
    When the job "import-order" runs and every retry of "import-order:send" is due
    Then the job "import-order:send" is "DeadLettered" after 4 attempts

    Examples:
      | fails                                   |
      | answers 408                             |
      | answers 429                             |
      | answers 500                             |
      | answers 502                             |
      | does not answer within 30 seconds       |

  Scenario: A delivery retries a failure that may pass even when the job retries no exception
    And the job "import-order" returns {"orderId": 981}, retries 3 times except on any exception, and sends its result to "erp" at "api/orders"
    And the "erp" endpoint answers 503 on every request
    When the job "import-order" runs and every retry of "import-order:send" is due
    Then the job "import-order:send" is "DeadLettered" after 4 attempts

  Scenario Outline: A refusal that retrying cannot fix dead-letters the delivery at once
    And the job "import-order" returns {"orderId": 981}, retries 3 times and sends its result to "erp" at "api/orders"
    And the "erp" endpoint answers <status>
    When the job "import-order" runs
    Then the job "import-order:send" is "DeadLettered" after 1 attempt with the code "CRN-DELIVERY-REFUSED" naming the status <status> and the client "erp"

    Examples:
      | status |
      | 400    |
      | 401    |
      | 403    |
      | 404    |
      | 422    |
      | 302    |

  Scenario: A redirect that turns the POST into a GET dead-letters the delivery
    And the job "import-order" returns {"orderId": 981}, retries 3 times and sends its result to "erp" at "api/orders"
    And the "erp" endpoint redirects the POST to a GET that answers 200
    When the job "import-order" runs
    Then the job "import-order:send" is "DeadLettered" after 1 attempt with the code "CRN-DELIVERY-REFUSED" saying the client "erp" redirected it to a GET

  Scenario: The delivery's run report says what the target answered
    And the job "import-order" returns {"orderId": 981} and sends its result to "erp" at "api/orders"
    And the "erp" endpoint answers 201 with the body {"erpId": "SO-1042"}
    When the job "import-order" runs
    Then the summary of the "import-order:send" job is '201 from erp: {"erpId": "SO-1042"}'

  Scenario: An answer whose body cannot be read still counts by its status
    And the job "import-order" returns {"orderId": 981} and sends its result to "erp" at "api/orders"
    And the "erp" endpoint answers 201 with the content type "text/plain; charset=utf8mb4"
    When the job "import-order" runs
    Then the job "import-order:send" is "Succeeded"
    And the summary of the "import-order:send" job is '201 from erp: '

  Scenario: Replaying a dead-lettered delivery sends the same body again
    And the job "import-order" returns {"orderId": 981} and sends its result to "erp" at "api/orders"
    And the "erp" endpoint answers 400
    And the job "import-order" has run and "import-order:send" is dead-lettered
    When the "erp" endpoint answers 201 and the job "import-order:send" is replayed
    Then the job "import-order:send" is "Succeeded"
    And the last request to "erp" has the body {"orderId": 981} and the same "Idempotency-Key" as the first

  Scenario: A failing delivery alerts like any job
    And a Slack channel "ops" with a fake webhook
    And the alert default channels are "ops"
    And the job "import-order" returns {"orderId": 981} and sends its result to "erp" at "api/orders"
    And the "erp" endpoint answers 400
    When the job "import-order" runs
    Then the "ops" webhook has received 1 message saying "import-order:send" is failing

  Scenario: Sign the delivery with Standard Webhooks
    And the job "import-order" returns {"orderId": 981} and sends its result to "erp" at "api/orders" signed with the secret "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"
    When the job "import-order" runs
    Then that request has the headers "webhook-id", "webhook-timestamp" and "webhook-signature"
    And "webhook-id" equals the "Idempotency-Key"
    And "webhook-signature" verifies over the body with that secret under the Standard Webhooks scheme

  Scenario: The signing secret is never stored or logged
    And the job "import-order" returns {"orderId": 981} and sends its result to "erp" at "api/orders" signed with the secret "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"
    When the job "import-order" runs
    Then no stored job, attempt, log line or audit entry contains "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"

  # The API and MCP calls go to an in-process host over the same storage, as an agent with "jobs:write".
  Scenario: A remote caller can move a pending delivery but never change its body
    And the current time is 2026-12-04T10:00:00Z
    And the job "import-order" returns {"orderId": 981}, retries 3 times and sends its result to "erp" at "api/orders" signed with the secret "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"
    And the "erp" endpoint answers 503 on every request
    And the job "import-order" has run and "import-order:send" waits for its next attempt
    And the agent has the permission "jobs:write"
    When the agent sends PATCH "/cronlyn/api/v1/jobs/{id}" for "import-order:send" with the body {"payload": {"orderId": 1, "total": 0}}
    Then the response is HTTP 403 and the problem has the code "CRN-JOB-NOT-EXPOSED"
    When the agent calls "update_job" for "import-order:send" with runAt 2026-12-04T16:45:00Z, the payload {"orderId": 1, "total": 0} and dryRun=true
    Then the call is refused with code "CRN-JOB-NOT-EXPOSED"
    When the agent calls "update_job" for "import-order:send" with runAt 2026-12-04T16:45:00Z, the payload {"orderId": 1, "total": 0} and dryRun=false
    Then the call is refused with code "CRN-JOB-NOT-EXPOSED"
    When the agent calls "update_job" for "import-order:send" with runAt 2026-12-04T16:45:00Z
    Then "import-order:send" is due at 2026-12-04T16:45:00Z with the payload {"orderId": 981}

  Scenario: Refuse a client without an absolute base address at startup
    And a named HTTP client "billing" with no base address
    And the job "import-order" sends its result to "billing" at "api/orders"
    When the application starts
    Then startup fails with "CRN-INVALID-REQUEST" naming the client "billing" and the job "import-order"

  Scenario: Refuse a plain-HTTP target outside loopback at startup
    And a named HTTP client "legacy" with the base address "http://legacy.example.test/"
    And the job "import-order" sends its result to "legacy" at "api/orders"
    When the application starts
    Then startup fails with "CRN-INVALID-REQUEST" saying the client "legacy" must use HTTPS

  Scenario: Refuse a path that is not relative to the client's base address at startup
    And the job "import-order" returns {"orderId": 981} and sends its result to "erp" at "/api/orders"
    When the application starts
    Then startup fails with "CRN-INVALID-REQUEST" saying the path "/api/orders" of "import-order" is not relative

  Scenario: Allow plain HTTP on loopback for a local receiver
    And a named HTTP client "local" with the base address "http://localhost:5080/"
    And the job "import-order" returns {"orderId": 981} and sends its result to "local" at "api/orders"
    When the job "import-order" runs
    Then the "local" endpoint has received 1 POST to "/api/orders"

  Scenario: Refuse a job that returns no result at startup
    And the job "purge-temp-files" returns no result and sends its result to "erp" at "api/purges"
    When the application starts
    Then startup fails with "CRN-INVALID-REQUEST" saying "purge-temp-files" returns no result to send

  Scenario: Refuse a signing secret that is not a Standard Webhooks secret at startup
    And the job "import-order" returns {"orderId": 981} and sends its result to "erp" at "api/orders" signed with the secret "whsec_not-base64!"
    When the application starts
    Then startup fails with "CRN-INVALID-REQUEST" saying the signing secret of "import-order" is not a Standard Webhooks secret
