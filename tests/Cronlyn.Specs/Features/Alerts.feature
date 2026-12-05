@v1
Feature: Alerts and monitors
  As an operator
  I want my team's chat to hear when a job keeps failing, misses its deadline or runs too long, and when it recovers
  So that we learn about a problem before our users do, without a message for every attempt

  Scenario: Alert a Slack channel when a job is dead-lettered, once, then when it recovers
    Given a Slack channel "ops" with a fake webhook
    And "sync-invoices" alerts the channel "ops"
    And "sync-invoices" throws an HttpRequestException on every attempt
    When an execution of "sync-invoices" is dead-lettered
    Then within 15 seconds the "ops" webhook has received 1 message
    And that message says "sync-invoices" is failing, with the last error "System.Net.Http.HttpRequestException"
    When another execution of "sync-invoices" is dead-lettered
    Then 15 seconds later the "ops" webhook has still received 1 message
    When "sync-invoices" stops throwing and an execution of it succeeds
    Then within 15 seconds the "ops" webhook has received 2 messages, the second saying "sync-invoices" recovered

  Scenario: Open an incident only after several failures in a row
    Given a Slack channel "ops" with a fake webhook
    And "sync-invoices" alerts the channel "ops" after 3 dead-lettered executions in a row
    And "sync-invoices" throws an HttpRequestException on every attempt
    When 2 executions of "sync-invoices" are dead-lettered
    Then 15 seconds later the "ops" webhook has received no message
    When a third execution of "sync-invoices" is dead-lettered
    Then within 15 seconds the "ops" webhook has received 1 message saying "sync-invoices" failed 3 times in a row

  Scenario: Alert when a job has not succeeded by its daily deadline
    Given the current time is 2026-12-04T05:00:00Z
    And a Microsoft Teams channel "oncall" with a fake webhook
    And "import-rates" must succeed every day by 07:00 in time zone "Europe/Brussels", with a grace of 15 minutes
    And "import-rates" alerts the channel "oncall"
    When the clock advances to 2026-12-04T06:14:00Z
    Then the "oncall" webhook has received no message
    When the clock advances to 2026-12-04T06:15:15Z
    Then the "oncall" webhook has received 1 adaptive card saying "import-rates" missed its 07:00 deadline (Europe/Brussels)
    And the "cronlyn-job:import-rates" health check reports "Unhealthy"
    When "import-rates" is enqueued and succeeds at 2026-12-04T06:30:00Z
    Then within 15 seconds the "oncall" webhook has received 2 adaptive cards, the second saying "import-rates" recovered
    And the "cronlyn-job:import-rates" health check reports "Healthy"

  Scenario: Alert when a job has not succeeded within its window
    Given the current time is 2026-12-04T01:00:00Z
    And a Slack channel "ops" with a fake webhook
    And "nightly-report" runs with cron "0 2 * * *"
    And "nightly-report" must succeed within 25 hours
    And "nightly-report" alerts the channel "ops" after 100 dead-lettered executions in a row
    And "nightly-report" throws an HttpRequestException on every attempt
    When the clock advances to 2026-12-05T02:00:15Z
    Then the "ops" webhook has received 1 message saying "nightly-report" has not succeeded for 25 hours
    And the "cronlyn-job:nightly-report" health check reports "Unhealthy"

  Scenario: Alert on a run that takes too long, and when it ends
    Given a Slack channel "ops" with a fake webhook
    And "import-catalog" alerts the channel "ops" when a run takes longer than 30 minutes
    When an execution of "import-catalog" has been running for 29 minutes
    Then the "ops" webhook has received no message
    When it has been running for 30 minutes and 15 seconds
    Then the "ops" webhook has received 1 message naming the execution and its 30 minutes limit
    When the execution succeeds after 42 minutes
    Then within 15 seconds the "ops" webhook has received 2 messages, the second saying the execution finished after 42 minutes

  Scenario: Send one message per incident across nodes
    Given 3 nodes are running
    And a webhook channel "pager" with a fake endpoint on every node
    And "sync-invoices" alerts the channel "pager"
    And "sync-invoices" throws an HttpRequestException on every attempt
    When an execution of "sync-invoices" is dead-lettered
    And the clock advances by 1 minute
    Then the "pager" endpoint has received exactly 1 post
    And its JSON body has "event" = "opened", "kind" = "Failing" and "jobName" = "sync-invoices"

  Scenario: Sign the posts of a webhook channel
    Given a webhook channel "pager" with a fake endpoint and the signing secret "s3cr3t"
    When a test alert is sent to "pager"
    Then the post carries the header "X-Cronlyn-Signature" = "sha256=" followed by the hex HMAC-SHA256 of its body with the key "s3cr3t"

  Scenario: Retry a post the channel refuses
    Given a Slack channel "ops" whose fake webhook answers HTTP 500 twice, then HTTP 200
    And "sync-invoices" alerts the channel "ops"
    And "sync-invoices" throws an HttpRequestException on every attempt
    When an execution of "sync-invoices" is dead-lettered
    And the clock advances by 5 minutes
    Then the "ops" webhook has received the same message 3 times, 2 minutes apart
    And Cronlyn logs the warning "AlertNotSent" 2 times, naming the channel "ops" and the status 500

  Scenario: Send every job's incidents to the default channels
    Given a Slack channel "ops" with a fake webhook, as the default channel
    And "heartbeat" turns its alerts off
    And "sync-invoices" and "heartbeat" throw an HttpRequestException on every attempt
    When an execution of each is dead-lettered
    Then within 15 seconds the "ops" webhook has received 1 message, about "sync-invoices"

  Scenario: Send a test alert from code
    Given a Slack channel "ops" with a fake webhook
    When I send a test alert to "ops" through AlertService
    Then the "ops" webhook has received 1 message saying it is a test from Cronlyn
    And the action is recorded in the audit log as "send-test-alert" with the target "ops"

  Scenario: Keep a webhook URL secret when its channel fails
    Given a Slack channel "ops" whose fake webhook is "https://hooks.slack.com/services/T0000/B0000/XXXXXXXXXXXXXXXXXXXXXXXX" and answers HTTP 404
    When I send a test alert to "ops" through AlertService
    Then the call throws a CronlynException with code "CRN-ALERT-FAILED" naming the channel "ops" and the status 404
    And neither the exception, the audit log nor Cronlyn's logs contain "XXXXXXXXXXXXXXXXXXXXXXXX"

  Scenario: Refuse a webhook that is not HTTPS
    When the application registers a Slack channel "ops" with the webhook "http://hooks.example.com/services/x"
    Then the application fails to start with a message saying the webhook of "ops" must use HTTPS
