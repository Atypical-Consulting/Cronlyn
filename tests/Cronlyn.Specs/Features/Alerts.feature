@v1
Feature: Alerts
  As an operator
  I want my team's chat to hear when a job keeps failing, misses its deadline or runs too long, and when it recovers
  So that we learn about a problem before our users do, without a message for every attempt

  Scenario: Alert a Slack channel when a job is dead-lettered, once, then when it recovers
    Given a Slack channel "ops" with a fake webhook
    And "sync-invoices" alerts the channel "ops"
    And "sync-invoices" throws an HttpRequestException on every attempt
    When an execution of "sync-invoices" is dead-lettered
    Then the "ops" webhook has received 1 message
    And that message says "sync-invoices" is failing, with the last error "System.Net.Http.HttpRequestException"
    And the scheduler health lists a "Failing" item for "sync-invoices"
    When another execution of "sync-invoices" is dead-lettered
    Then the "ops" webhook has still received 1 message
    When "sync-invoices" stops throwing and an execution of it succeeds
    Then the "ops" webhook has received 2 messages, the second saying "sync-invoices" recovered
    And the scheduler health lists no "Failing" item for "sync-invoices"

  Scenario: Open an incident only after several failures in a row
    Given a Slack channel "ops" with a fake webhook
    And "sync-invoices" alerts the channel "ops" after 3 dead-lettered executions in a row
    And "sync-invoices" throws an HttpRequestException on every attempt
    When 2 executions of "sync-invoices" are dead-lettered
    Then the "ops" webhook has received no message
    When a third execution of "sync-invoices" is dead-lettered
    Then the "ops" webhook has received 1 message saying "sync-invoices" failed 3 times in a row

  Scenario: Keep one incident for a long failure streak, whatever retention deletes
    Given a Slack channel "ops" with a fake webhook
    And "sync-invoices" alerts the channel "ops"
    And "sync-invoices" succeeded once on 2026-11-01, then was dead-lettered every day until 2026-12-04
    When the daily cleanup deletes the success of 2026-11-01
    And another execution of "sync-invoices" is dead-lettered
    Then the "ops" webhook has received 1 message in all, sent when the first execution was dead-lettered

  Scenario: Alert when a job has not succeeded by its deadline
    Given the current time is 2026-12-04T05:00:00Z
    And a Microsoft Teams channel "oncall" with a fake webhook
    And "import-rates" must succeed by "0 7 * * 1-5" in time zone "Europe/Brussels", with a grace of 15 minutes
    And "import-rates" alerts the channel "oncall"
    When the clock advances to 2026-12-04T06:14:59Z
    Then the "oncall" webhook has received no message
    When the clock advances to 2026-12-04T06:15:15Z
    Then the "oncall" webhook has received 1 adaptive card saying "import-rates" missed its deadline of 2026-12-04 07:00 (Europe/Brussels)
    And the "cronlyn-job:import-rates" health check reports "Unhealthy"
    And the scheduler health lists a "MissedDeadline" item for "import-rates"
    When "import-rates" is enqueued and succeeds at 2026-12-04T06:30:00Z
    Then within 15 seconds the "oncall" webhook has received 2 adaptive cards, the second saying "import-rates" recovered
    And the "cronlyn-job:import-rates" health check reports "Healthy"

  Scenario: Judge no deadline on the days the deadline schedule leaves out
    Given the current time is 2026-12-04T05:00:00Z
    And a Slack channel "ops" with a fake webhook
    And "import-rates" must succeed by "0 7 * * 1-5" in time zone "Europe/Brussels", with a grace of 15 minutes
    And "import-rates" alerts the channel "ops"
    And "import-rates" is enqueued and succeeds at 2026-12-04T05:30:00Z
    When the clock advances to 2026-12-07T05:00:00Z
    Then the "ops" webhook has received no message
    When the clock advances to 2026-12-07T06:15:15Z
    Then the "ops" webhook has received 1 message saying "import-rates" missed its deadline of 2026-12-07 07:00 (Europe/Brussels)

  Scenario: Judge only the deadlines after the job was first registered
    Given the current time is 2026-12-04T06:10:00Z
    And a Slack channel "ops" with a fake webhook
    And "import-rates" must succeed by "0 7 * * *" in time zone "Europe/Brussels", with a grace of 15 minutes
    And "import-rates" alerts the channel "ops"
    When the clock advances to 2026-12-04T06:20:00Z
    Then the "ops" webhook has received no message

  Scenario: Follow a deadline across a daylight saving change
    Given the current time is 2027-03-26T12:00:00Z
    And a Slack channel "ops" with a fake webhook
    And "import-rates" must succeed by "0 7 * * *" in time zone "Europe/Brussels", with a grace of 15 minutes
    And "import-rates" alerts the channel "ops"
    And "import-rates" succeeds every day at 05:30 Brussels time until 2027-03-27
    When the clock advances to 2027-03-28T05:14:59Z
    Then the "ops" webhook has received no message
    When the clock advances to 2027-03-28T05:15:15Z
    Then the "ops" webhook has received 1 message saying "import-rates" missed its deadline of 2027-03-28 07:00 (Europe/Brussels)

  Scenario: Alert when a job has not succeeded within its window
    Given the current time is 2026-12-04T01:00:00Z
    And a Slack channel "ops" with a fake webhook
    And "nightly-report" runs with cron "0 2 * * *"
    And "nightly-report" must succeed within 25 hours
    And "nightly-report" alerts the channel "ops" after 100 dead-lettered executions in a row
    And "nightly-report" throws an HttpRequestException on every attempt
    When the clock advances to 2026-12-05T02:00:15Z
    Then the "ops" webhook has received 1 message saying "nightly-report" has not succeeded for 25 hours
    And the scheduler health lists a "NoRecentSuccess" item for "nightly-report"

  Scenario: Alert on a run that takes too long, and when it ends
    Given a Slack channel "ops" with a fake webhook
    And "import-catalog" alerts the channel "ops" when a run takes longer than 30 minutes
    When an execution of "import-catalog" has been running for 29 minutes and 59 seconds
    Then the "ops" webhook has received no message
    When it has been running for 30 minutes
    Then the "ops" webhook has received 1 message naming the execution and its limit of 30 minutes
    And the scheduler health lists a "Slow" item for that execution
    When the execution succeeds after 42 minutes
    Then the "ops" webhook has received 2 messages, the second saying the execution finished after 42 minutes

  Scenario: Two slow executions of one job are two incidents
    Given a Slack channel "ops" with a fake webhook
    And "import-catalog" allows 2 concurrent executions and alerts the channel "ops" when a run takes longer than 30 minutes
    When 2 executions of "import-catalog" have been running for 30 minutes
    Then the "ops" webhook has received 2 messages, one naming each execution
    When the first execution succeeds
    Then the "ops" webhook has received 3 messages, the third saying the first execution finished
    And the scheduler health still lists a "Slow" item for the second execution

  Scenario: Send one message per incident across nodes
    Given 3 nodes are running
    And a webhook channel "pager" with a fake endpoint on every node
    And "sync-invoices" alerts the channel "pager"
    And "sync-invoices" throws an HttpRequestException on every attempt
    When 3 executions of "sync-invoices" are dead-lettered, one on each node
    And the clock advances by 1 minute
    Then the "pager" endpoint has received exactly 1 post
    And its JSON body has "event" = "opened", "kind" = "Failing" and "jobName" = "sync-invoices"

  Scenario: Sign the posts of a webhook channel
    Given the current time is 2026-12-04T10:00:00Z
    And a webhook channel "pager" with a fake endpoint and the signing secret "s3cr3t"
    When I send a test alert to "pager" through AlertService
    Then the post's JSON body has "event" = "test" and "sentAt" = "2026-12-04T10:00:00Z"
    And the post carries the header "X-Cronlyn-Signature" = "sha256=" followed by the lowercase hex HMAC-SHA256 of its body with the key "s3cr3t"

  Scenario: Retry a post the channel refuses
    Given the current time is 2026-12-04T10:00:00Z
    And a Slack channel "ops" whose fake webhook answers HTTP 500 twice, then HTTP 200
    And "sync-invoices" alerts the channel "ops"
    And "sync-invoices" throws an HttpRequestException on every attempt
    When an execution of "sync-invoices" is dead-lettered at 2026-12-04T10:00:00Z
    And the clock advances to 2026-12-04T10:05:00Z
    Then the "ops" webhook has received the same message 3 times, at 10:00:00, 10:02:00 and 10:04:00
    And Cronlyn logs the warning "AlertNotSent" 2 times, naming the channel "ops" and the status 500

  Scenario: Retry a recovery message the channel refuses
    Given the current time is 2026-12-04T10:00:00Z
    And a Slack channel "ops" with a fake webhook
    And "sync-invoices" alerts the channel "ops"
    And "sync-invoices" has an open "Failing" incident whose opening message was delivered
    And the "ops" webhook answers HTTP 503 once, then HTTP 200
    When an execution of "sync-invoices" succeeds at 2026-12-04T10:00:00Z
    And the clock advances to 2026-12-04T10:03:00Z
    Then the "ops" webhook has received the recovery message 2 times, at 10:00:00 and 10:02:00

  Scenario: Give up on a post after an hour
    Given the current time is 2026-12-04T10:00:00Z
    And a Slack channel "ops" whose fake webhook answers HTTP 500 every time
    And "sync-invoices" alerts the channel "ops"
    And "sync-invoices" throws an HttpRequestException on every attempt
    When an execution of "sync-invoices" is dead-lettered at 2026-12-04T10:00:00Z
    And the clock advances to 2026-12-04T12:00:00Z
    Then the "ops" webhook has received the message 31 times, the last at 11:00:00
    And Cronlyn logs the error "AlertDropped" once, naming the channel "ops"

  Scenario: Time out a post through the clock
    Given a Slack channel "ops" whose fake webhook never answers
    When I send a test alert to "ops" through AlertService
    And the clock advances by 10 seconds
    Then the call throws a CronlynException with code "CRN-ALERT-FAILED" naming the channel "ops" and saying it got no answer within 10 seconds

  Scenario: Send every job's incidents to the default channels
    Given a Slack channel "ops" with a fake webhook, as the default channel
    And "heartbeat" turns its alerts off
    And "sync-invoices" and "heartbeat" throw an HttpRequestException on every attempt
    When an execution of each is dead-lettered
    Then the "ops" webhook has received 1 message, about "sync-invoices"

  Scenario: Send a test alert from code
    Given a Slack channel "ops" with a fake webhook
    When I send a test alert to "ops" through AlertService
    Then the "ops" webhook has received 1 message saying it is a test from Cronlyn
    And the action is recorded in the audit log as "send-test-alert" with the target "ops"

  Scenario: Keep a webhook URL secret when its channel fails
    Given HttpClient tracing is recorded with OpenTelemetry's default sampler
    And a Slack channel "ops" whose fake webhook is "https://hooks.slack.com/services/T0000/B0000/XXXXXXXXXXXXXXXXXXXXXXXX" and answers HTTP 404
    When I send a test alert to "ops" through AlertService
    Then the call throws a CronlynException with code "CRN-ALERT-FAILED" naming the channel "ops" and the status 404
    And neither the exception, the audit log, Cronlyn's logs nor any recorded Activity tag contain "XXXXXXXXXXXXXXXXXXXXXXXX"

  Scenario: Never follow a redirect from a webhook
    Given a Slack channel "ops" whose fake webhook answers HTTP 302 to "https://elsewhere.example.com/"
    When I send a test alert to "ops" through AlertService
    Then the call throws a CronlynException with code "CRN-ALERT-FAILED" naming the channel "ops" and the status 302
    And nothing was posted to "https://elsewhere.example.com/"

  Scenario: Refuse a webhook that is not HTTPS
    When the application registers a Slack channel "ops" with the webhook "http://hooks.example.com/services/x"
    Then the application fails to start with a CronlynException "CRN-INVALID-REQUEST" saying the webhook of "ops" must use HTTPS

  Scenario: Refuse a job that alerts a channel nobody registered
    Given a Slack channel "ops" with a fake webhook
    When the application registers "sync-invoices" with the alert channel "billing"
    Then the application fails to start with a CronlynException "CRN-INVALID-REQUEST" naming the channel "billing" and the job "sync-invoices"
