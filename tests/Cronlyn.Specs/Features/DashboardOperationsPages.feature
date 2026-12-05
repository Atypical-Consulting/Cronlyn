@v1
Feature: Dashboard operations pages
  As an operator
  I want a Queues page and a Workers page in the dashboard
  So that I can see what waits in each queue, pause or resume a queue, and see which workers are alive and what they run

  # bUnit renders the pages through DashboardDriver against the in-memory storage; nodes are written with IJobStorage.HeartbeatAsync,
  # MarkDeadNodesAsync and StopNodeAsync, running jobs are claimed with TryAcquireAsync; time is a FakeTimeProvider.

  Background:
    Given the current time is 2026-12-04T10:00:00Z

  Scenario: List every queue, highest priority first, as Active or Paused
    Given the queues by priority are "critical", "default" and "bulk"
    And the queue "bulk" is paused with the reason "Nightly import running late"
    When an operator opens the Queues page
    Then the queues table lists "critical", "default" and "bulk", in that order
    And "critical" and "default" show "Active", and "bulk" shows "Paused"
    And no queue row shows "Running"

  Scenario: Show how many jobs wait in each queue
    Given the queues by priority are "critical", "default" and "bulk"
    And 3 "import-catalog" jobs are enqueued on the queue "bulk"
    And 1 "import-catalog" job is scheduled on the queue "bulk" for 2026-12-04T11:00:00Z
    When an operator opens the Queues page
    Then "bulk" shows "3 waiting"
    And "critical" and "default" show "0 waiting"

  Scenario: Show a waiting count from 1 000 up in short form, with the exact value on hover
    Given the queues by priority are "default" and "bulk"
    And 1500 "import-catalog" jobs are enqueued on the queue "bulk"
    When an operator opens the Queues page
    Then "bulk" shows "1.5k waiting" with the title "1 500"

  Scenario: Pause a queue without a reason from the Queues page
    Given "send-newsletter" runs on the queue "emails"
    When "alice@example.com" clicks "Pause" for the queue "emails" on the Queues page, leaves "Reason (optional)" empty and clicks "Pause queue"
    Then the queue "emails" is paused with no reason
    And the Queues page shows "emails" as "Paused by alice@example.com now"
    And the toast offers "Resume"
    And the audit log records "pause-queue" of "emails" by "alice@example.com"

  Scenario: Resume a paused queue from the Queues page
    Given "send-newsletter" runs on the queue "emails"
    And the queue "emails" is paused with the reason "Mail provider outage"
    When "alice@example.com" clicks "Resume" for the queue "emails" on the Queues page
    Then the queue "emails" is not paused
    And the Queues page shows "emails" as "Active"
    And the toast says "Resumed emails." and offers "Pause again"
    And the audit log records "resume-queue" of "emails" by "alice@example.com"

  Scenario: A reader sees the queues without Pause or Resume, and the server refuses both
    Given the queues by priority are "default" and "emails"
    And the queue "emails" is paused with the reason "Mail provider outage"
    And "bob@example.com" has a role that maps to "jobs:read" only
    When "bob@example.com" opens the Queues page
    Then the queues table lists "default" and "emails", in that order
    And it shows no "Pause" or "Resume" button
    And pausing the queue "default" on the server as "bob@example.com" is refused with "'pause-queue' needs the permission 'jobs:write', which this user does not have."
    And resuming the queue "emails" on the server as "bob@example.com" is refused with "'resume-queue' needs the permission 'jobs:write', which this user does not have."
    And the audit log records the refused "pause-queue" of "default" and the refused "resume-queue" of "emails" by "bob@example.com"
    And the queue "default" is not paused and the queue "emails" is paused

  Scenario: A queue an Authorize rule hides is left out, and so are the counts
    Given the security maps the role "ops" to all permissions
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    And the queues by priority are "default" and "billing"
    And 2 "import-catalog" jobs are enqueued on the queue "default"
    And the node "worker-a" sent its last heartbeat 5 seconds ago and runs 1 "import-catalog" job
    When a user in the role "ops" opens the Queues page
    Then the queues table lists "default" only
    And no queue row shows a waiting count
    When they open the Workers page
    Then the workers table shows "worker-a" as "Live" with no running count

  Scenario: See each live worker, how many jobs it runs and its last heartbeat
    Given the node "worker-a" sent its last heartbeat 5 seconds ago and runs 2 "import-catalog" jobs
    And the node "worker-b" sent its last heartbeat 12 seconds ago and runs no job
    When an operator opens the Workers page
    Then the workers table shows "worker-a" as "Live", running 2, with the last heartbeat "5 s ago"
    And it shows "worker-b" as "Live", running 0, with the last heartbeat "12 s ago"

  Scenario: Show the workers lost in the last 24 hours, not older ones or workers stopped on purpose
    Given the node "worker-c" was marked lost with its last heartbeat at 2026-12-04T07:00:00Z
    And the node "worker-d" was marked lost with its last heartbeat at 2026-12-03T04:00:00Z
    And the node "worker-e" stopped gracefully at 2026-12-04T09:00:00Z
    When an operator opens the Workers page
    Then the workers table shows "worker-c" as "Lost", with the last heartbeat "3 h ago"
    And it does not list "worker-d" or "worker-e"

  Scenario: Open a worker to see what it runs
    Given the node "worker-a" sent its last heartbeat 5 seconds ago and runs 2 "import-catalog" jobs
    And the node "worker-c" was marked lost with its last heartbeat at 2026-12-04T07:00:00Z
    When an operator opens the Workers page and clicks "worker-a"
    Then the sheet "worker-a" shows "Live · heartbeat 5 s ago" and "Running 2"
    And its "Running now" list shows the 2 running "import-catalog" executions, each linking to the job "import-catalog" and to its execution
    When the operator closes the sheet and clicks "worker-c"
    Then the sheet "worker-c" shows "Lost, 3 h ago" and "This worker stopped sending heartbeats. Cronlyn requeued what it was running; nothing is lost."

  Scenario: Reach the Workers page from the sidebar and the palette
    When an operator opens "/cronlyn"
    Then the sidebar group "Configure" lists "Schedules", "Queues" and "Workers", in that order, with "Workers" linking to "/cronlyn/workers"
    When the operator types "work" in the command palette
    Then the palette offers "Workers", which opens "/cronlyn/workers"
