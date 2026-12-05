@v1
Feature: Webhook triggers
  As a developer integrating Cronlyn with other systems
  I want a signed webhook from another system to enqueue a job
  So that a push from Shopify, GitHub or our own services runs as a durable job, once

  # Requests go through the application's test server; time is a FakeTimeProvider.

  Background:
    Given the webhooks are mapped at "/cronlyn/hooks"

  Scenario: A signed webhook enqueues its job and answers at once
    And the job "import-order" takes a ShopifyOrder and runs on the webhook "shopify" verified by HMAC-SHA256 in "X-Shopify-Hmac-Sha256", base64, with the secret "shpss_test"
    When a client posts {"id": 981, "total_price": "42.50"} to "/cronlyn/hooks/shopify" signed with "shpss_test"
    Then the response is HTTP 202 with the id of a new "import-order" job
    And that job's payload is {"id": 981, "total_price": "42.50"}
    And that job is "Enqueued"

  Scenario: Refuse a webhook whose signature does not match
    And the job "import-order" takes a ShopifyOrder and runs on the webhook "shopify" verified by HMAC-SHA256 in "X-Shopify-Hmac-Sha256", base64, with the secret "shpss_test"
    When a client posts {"id": 981} to "/cronlyn/hooks/shopify" signed with "not-the-secret"
    Then the response is HTTP 401 with the code "CRN-WEBHOOK-SIGNATURE"
    And no "import-order" job exists

  Scenario: Refuse a webhook without a signature
    And the job "import-order" takes a ShopifyOrder and runs on the webhook "shopify" verified by HMAC-SHA256 in "X-Shopify-Hmac-Sha256", base64, with the secret "shpss_test"
    When a client posts {"id": 981} to "/cronlyn/hooks/shopify" without the header "X-Shopify-Hmac-Sha256"
    Then the response is HTTP 401 with the code "CRN-WEBHOOK-SIGNATURE"
    And no "import-order" job exists

  Scenario: A webhook delivered twice runs its job once
    And the job "on-push" runs on the webhook "github" verified by HMAC-SHA256 in "X-Hub-Signature-256", hex with the prefix "sha256=", with the secret "gh_test", deduplicated by "X-GitHub-Delivery"
    When a client posts the same signed body twice to "/cronlyn/hooks/github" with "X-GitHub-Delivery" "72d3162e-cc78-11e3-81ab-4c9367dc0958"
    Then both responses are HTTP 202 with the same job id
    And 1 "on-push" job exists

  Scenario: Verify Standard Webhooks and use its id as the idempotency key
    And the job "sync-user" runs on the webhook "clerk" verified by Standard Webhooks with the secret "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"
    When a client posts {"type": "user.created"} to "/cronlyn/hooks/clerk" signed under Standard Webhooks with the id "msg_2KWPBgLlAfxdpx2AI54pPJ85f4W" and the current time
    Then the response is HTTP 202
    And the "sync-user" job has the idempotency key "msg_2KWPBgLlAfxdpx2AI54pPJ85f4W"

  Scenario: Refuse a Standard Webhooks request whose timestamp is more than 5 minutes away
    And the job "sync-user" runs on the webhook "clerk" verified by Standard Webhooks with the secret "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"
    When a client posts {"type": "user.created"} to "/cronlyn/hooks/clerk" signed under Standard Webhooks with a timestamp 6 minutes old
    Then the response is HTTP 401 with the code "CRN-WEBHOOK-SIGNATURE" saying the timestamp is outside the 5-minute window
    And no "sync-user" job exists

  Scenario: Accept an API key with jobs:write and audit the call
    And the API key "erp-bridge" is configured by its SHA-256 hash with "jobs:write"
    And the job "import-order" runs on the webhook "erp" that requires an API key
    When a client posts {"id": 981} to "/cronlyn/hooks/erp" with the key "erp-bridge"
    Then the response is HTTP 202
    And the audit log records the actor "api-key:erp-bridge", the source "webhook" and the action "schedule_job"

  Scenario: Refuse an API key without jobs:write
    And the API key "read-only" is configured by its SHA-256 hash with "jobs:read"
    And the job "import-order" runs on the webhook "erp" that requires an API key
    When a client posts {"id": 981} to "/cronlyn/hooks/erp" with the key "read-only"
    Then the response is HTTP 403 with the code "CRN-FORBIDDEN"
    And no "import-order" job exists

  Scenario: Verify with your own rule
    And the job "charge-sync" runs on the webhook "stripe" verified by a rule that accepts only the header "Stripe-Signature" "t=1,v1=good"
    When a client posts {"id": "evt_1"} to "/cronlyn/hooks/stripe" with the header "Stripe-Signature" "t=1,v1=good"
    Then the response is HTTP 202
    When a client posts {"id": "evt_2"} to "/cronlyn/hooks/stripe" with the header "Stripe-Signature" "t=1,v1=bad"
    Then the response is HTTP 401 with the code "CRN-WEBHOOK-SIGNATURE"
    And 1 "charge-sync" job exists

  Scenario: Map headers and body to the payload
    And the job "on-push" takes a PushEvent and runs on the webhook "github" that maps the header "X-GitHub-Event" and the body's "repository.full_name"
    When a client posts {"repository": {"full_name": "acme/shop"}} to "/cronlyn/hooks/github", signed, with "X-GitHub-Event" "push"
    Then the response is HTTP 202
    And the "on-push" job's payload is {"event": "push", "repository": "acme/shop"}

  Scenario: A map that returns nothing ignores the call
    And the job "on-push" runs on the webhook "github" that maps a "ping" event to nothing
    When a client posts {"zen": "Keep it logically awesome."} to "/cronlyn/hooks/github", signed, with "X-GitHub-Event" "ping"
    Then the response is HTTP 200 with the body {"ignored": true}
    And no "on-push" job exists

  Scenario: Refuse a body that does not match the payload type
    And the job "import-order" takes a ShopifyOrder and runs on the webhook "shopify" verified by HMAC-SHA256 in "X-Shopify-Hmac-Sha256", base64, with the secret "shpss_test"
    When a client posts "not json" to "/cronlyn/hooks/shopify" signed with "shpss_test"
    Then the response is HTTP 400 with the code "CRN-INVALID-REQUEST"
    And no "import-order" job exists

  Scenario: Refuse a body over the size limit before reading it all
    And the job "import-order" takes a ShopifyOrder and runs on the webhook "shopify" verified by HMAC-SHA256 in "X-Shopify-Hmac-Sha256", base64, with the secret "shpss_test"
    When a client posts a body of 1048577 bytes to "/cronlyn/hooks/shopify"
    Then the response is HTTP 413 with the code "CRN-WEBHOOK-TOO-LARGE"
    And no "import-order" job exists

  Scenario: An unknown webhook name is not found
    When a client posts {} to "/cronlyn/hooks/unknown"
    Then the response is HTTP 404 with the code "CRN-NOT-FOUND"

  Scenario: The secret is never stored, logged or shown
    And the job "import-order" takes a ShopifyOrder and runs on the webhook "shopify" verified by HMAC-SHA256 in "X-Shopify-Hmac-Sha256", base64, with the secret "shpss_test"
    When a client posts {"id": 981} to "/cronlyn/hooks/shopify" signed with "shpss_test"
    And a client posts {"id": 982} to "/cronlyn/hooks/shopify" signed with "not-the-secret"
    Then no stored job, log line, audit entry or ProblemDetails contains "shpss_test"

  Scenario: Refuse a webhook without a verifier at startup
    And the job "import-order" runs on the webhook "shopify" with no verifier
    When the application starts
    Then startup fails with "CRN-INVALID-REQUEST" naming the webhook "shopify" and the job "import-order"

  Scenario: Refuse two jobs on the same webhook name at startup
    And the job "import-order" runs on the webhook "shopify" verified by Standard Webhooks with the secret "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"
    And the job "import-refund" runs on the webhook "shopify" verified by Standard Webhooks with the secret "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw"
    When the application starts
    Then startup fails with "CRN-INVALID-REQUEST" naming the webhook "shopify" and both jobs

  Scenario: Refuse a Standard Webhooks secret that is not a base64 key at startup
    And the job "sync-user" runs on the webhook "clerk" verified by Standard Webhooks with the secret "whsec_not base64!"
    When the application starts
    Then startup fails with "CRN-INVALID-REQUEST" saying the secret of the webhook "clerk" is not a Standard Webhooks secret

  Scenario: Mapping the webhooks without the HTTP API says which call is missing
    And an application that calls AddCronlyn without AddApi
    When it calls app.MapCronlynWebhooks()
    Then startup fails with "The Cronlyn HTTP API is not registered: call cronlyn.AddApi() in AddCronlyn."
