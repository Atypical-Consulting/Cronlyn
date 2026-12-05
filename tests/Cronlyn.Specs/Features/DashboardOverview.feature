@v1
Feature: Dashboard overview
  As an operator
  I want one page that says whether the scheduler is fine and, if not, what to do about it
  So that I see the load, act on what is wrong and know what runs next without opening another page

  # The overview is rendered with bUnit on the first node's services (DashboardDriver), on in-memory storage, with time on a
  # FakeTimeProvider. Executions that feed Throughput finish through the engine, which writes its per-minute counters.

  Background:
    Given the current time is 2026-12-04T09:59:00Z

  Scenario: Say all clear when nothing needs attention
    And 3 executions of "crm-sync" are running
    When an operator opens the overview
    Then the headline reads "All clear · 3 running"
    And the "Needs attention" panel says "Nothing needs attention." and "No failing job, no dead letter, no waiting approval, no paused queue, no lost worker."

  Scenario: Name the failing jobs and the dead letters in the headline
    And "fraud-check" has 3 dead-lettered jobs that failed with "HttpRequestException", all 6 minutes ago
    When an operator opens the overview
    Then the headline reads "1 job failing · 3 dead-lettered"

  Scenario: Count the items when no job is failing
    And the queue "emails" was paused by "alice@example.com" 2 hours ago with the reason "Mail provider outage"
    When an operator opens the overview
    Then the headline reads "1 item needs attention"

  Scenario: Four KPI tiles, each a link to its page
    And 2 executions of "crm-sync" are running and 4 wait in the queue "default"
    And 39 executions of "crm-sync" succeeded and 1 was dead-lettered
    And the LLM spend is 0.3066 EUR today and 0.12 EUR yesterday
    When an operator opens the overview
    Then the KPI tiles read:
      | tile            | value      | caption                          | link                 | sparkline   |
      | Running         | 2          | on 1 worker · 4 waiting          | runs?state=Running   | last 60 min |
      | Succeeded       | 39         | 97.5 % success rate              | runs?state=Succeeded | last 60 min |
      | Dead-lettered   | 1          | across 1 job                     | dead-letters         | last 60 min |
      | LLM spend today | 0.3066 EUR | estimated · yesterday 0.1200 EUR | llm                  | last 7 days |
    And the LLM spend today tile has the tooltip "0.3066 EUR"

  Scenario Outline: Counts from 1 000 up are shortened, with the exact value on hover
    And <count> executions of "crm-sync" succeeded
    When an operator opens the overview
    Then the Succeeded tile shows "<shown>" with <tooltip>

    Examples:
      | count | shown | tooltip                |
      | 999   | 999   | no tooltip             |
      | 1200  | 1.2k  | the tooltip "1 200"    |
      | 13480 | 13.5k | the tooltip "13 480"   |

  Scenario: Tiles with nothing to show say so
    And 5 executions of "crm-sync" succeeded
    When an operator opens the overview
    Then the Dead-lettered tile shows "0" and "Nothing to retry", with no sparkline
    And the LLM spend today tile shows "–" and "No priced LLM call yet", with no sparkline

  Scenario: Counts are hidden while rules for single jobs are set
    And the security maps the role "ops" to all permissions
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    And "charge-card" in the queue "billing" is dead-lettered
    And "sync-invoices" in the queue "default" is dead-lettered
    When a user in the role "ops" opens the overview
    Then the Running, Succeeded and Dead-lettered tiles show "–" with the tooltip "Hidden: a count would reveal the jobs a rule hides."
    And the headline carries no dead-lettered count
    And the Throughput panel says "Hidden: a count would reveal the jobs a rule hides."
    And the "Needs attention" panel lists "sync-invoices" but not "charge-card"

  Scenario: Needs attention lists one row per subject, each with one action
    And "fraud-check" has 3 dead-lettered jobs that failed with "HttpRequestException", all 6 minutes ago
    And the queue "emails" was paused by "alice@example.com" 2 hours ago with the reason "Mail provider outage"
    When an operator opens the overview
    Then the "Needs attention" rows read, in this order:
      | subject     | meta                                                                      | action  | link              |
      | fraud-check | HttpRequestException · 6 min                                              | Retry 3 | jobs/fraud-check  |
      | emails      | Queue paused · Paused by alice@example.com 2 h ago: Mail provider outage  | Resume  | runs?queue=emails |

  Scenario: A viewer sees what needs attention but no action, and the server refuses the actions
    And the security maps the role "viewer" to "jobs:read"
    And "fraud-check" has 3 dead-lettered jobs that failed with "HttpRequestException", all 6 minutes ago
    And the queue "emails" was paused by "alice@example.com" 2 hours ago with the reason "Mail provider outage"
    When a user in the role "viewer" opens the overview
    Then the "fraud-check" row shows "3 dead" and no "Retry 3" button
    And the "emails" row shows no "Resume" button
    And retrying the dead-lettered "fraud-check" jobs and resuming the queue "emails" as that user on the server are both refused
    And both refusals are recorded in the audit log with the user's identity

  Scenario: Retry a job's dead letters from Needs attention
    And "fraud-check" has 3 dead-lettered jobs that failed with "HttpRequestException", all 6 minutes ago
    When an operator clicks "Retry 3" on the "fraud-check" row
    Then 3 "fraud-check" jobs are replayed with a fresh retry budget
    And each replay is recorded in the audit log with the operator's identity
    And the "fraud-check" row no longer offers "Retry"

  Scenario: Resume a paused queue from Needs attention
    And the queue "emails" was paused by "alice@example.com" 2 hours ago with the reason "Mail provider outage"
    When an operator clicks "Resume" on the "emails" row
    Then the queue "emails" is not paused
    And the audit log records "resume-queue" of "emails" by the operator
    And the "Needs attention" panel does not list "emails"

  @v2
  Scenario: Review a pending approval request from Needs attention
    And an approval request for "delete_job" on "nightly-report" is pending
    When an operator opens the overview
    Then the "Needs attention" panel lists "Review #1 waiting" about "nightly-report" with a "Review" link to "approvals/1"

  Scenario Outline: Throughput stacks the executions that finished, per bucket of the chosen range
    And these executions finish through the engine:
      | job      | outcome      | at                   |
      | crm-sync | Succeeded    | 2026-12-04T09:59:50Z |
      | crm-sync | Succeeded    | 2026-12-04T10:01:05Z |
      | crm-sync | Succeeded    | 2026-12-04T10:01:10Z |
      | crm-sync | Succeeded    | 2026-12-04T10:01:15Z |
      | crm-sync | DeadLettered | 2026-12-04T10:01:20Z |
      | crm-sync | Cancelled    | 2026-12-04T10:01:30Z |
    When an operator opens the overview at 2026-12-04T10:01:45Z and chooses "<range>" in the Throughput panel
    Then the Throughput panel says "<caption>" and the page's address carries "range=<key>"
    And its chart has <bars> bars, the last labelled "<last>"
    And the last bar stacks <succeeded> Succeeded, 1 "Skipped, expired, cancelled" and 1 Dead-lettered
    And the bars hold 6 executions in all

    Examples:
      | range | key | caption                               | bars | last  | succeeded |
      | 1 h   | 1h  | finished per minute, last 60 min, UTC | 60   | 10:01 | 3         |
      | 24 h  | 24h | finished per hour, last 24 h, UTC     | 24   | 10:00 | 3         |
      | 7 d   | 7d  | finished per day, last 7 days, UTC    | 7    | Today | 4         |

  Scenario: Next runs in plain words, soonest first
    And "heartbeat" runs with cron "*/10 * * * * *" in time zone "Europe/Brussels"
    And "nightly-report" runs with cron "0 2 * * *"
    And the recurring job "sync-customer-42" runs "sync-customer" every 45 minutes, added at runtime
    And "weekly-digest" runs with cron "0 9 * * 1"
    And the recurring job "weekly-digest" is paused with the reason "Holiday"
    When an operator opens the overview
    Then the "Next runs" rows read, in this order:
      | job              | schedule                    | tooltip                          | next          | date             |
      | heartbeat        | Every 10 seconds · Brussels | */10 * * * * * (Europe/Brussels) | in 10 s       |                  |
      | sync-customer-42 | Every 45 minutes · UTC      | every 00:45:00 (UTC)             | in 45 min     |                  |
      | nightly-report   | Every day at 02:00 · UTC    | 0 2 * * * (UTC)                  | in 16 h 1 min | Sat 5 Dec, 02:00 |
    And each job name links to its job page
    And the panel links "All 4" to "schedules"

  Scenario: The Queues panel lists each queue with its waiting count and one action
    And "send-newsletter" runs on the queue "emails"
    And 4 executions of "crm-sync" wait in the queue "default"
    And the queue "emails" was paused by "alice@example.com" 2 hours ago with the reason "Mail provider outage"
    When an operator opens the overview
    Then the Queues panel says "2 queues · 1 worker" and links "All queues" to "queues"
    And its rows read:
      | queue   | status | detail                                                    | waiting   | action |
      | default | Active |                                                           | 4 waiting | Pause  |
      | emails  | Paused | Paused by alice@example.com 2 h ago: Mail provider outage | 0 waiting | Resume |
