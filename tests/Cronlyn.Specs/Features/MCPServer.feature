@v1 @ai
Feature: MCP server
  As an AI agent connected to Cronlyn
  I want to inspect and operate the scheduler through MCP tools
  So that I can help operators without custom integration code

  Scenario: Mapping the MCP endpoint without registering it says which call is missing
    Given an application that calls AddCronlyn without AddMcp
    When it calls app.MapCronlynMcp()
    Then startup fails with "The Cronlyn MCP server is not registered: call cronlyn.AddMcp() in AddCronlyn."

  Scenario: List the available tools
    Given the MCP endpoint is mapped at "/cronlyn/mcp"
    When an MCP client lists the tools
    Then the tools are "list_jobs", "get_job", "get_execution_logs", "diagnose_job", "explain_failure", "list_job_types", "list_queues", "list_nodes", "get_health", "list_approvals", "schedule_job", "update_job", "trigger_job", "retry_job", "retry_jobs", "cancel_job", "cancel_jobs", "pause_job", "pause_queue", "backfill_job", "delete_job", "list_recurring_jobs" and "remove_recurring_job"
    And each tool has a JSON schema for its input and its output

  Scenario: Read-only access by default
    Given the MCP server is configured with default permissions
    When the agent calls "retry_job"
    Then the call is refused with code "CRN-FORBIDDEN"
    And the error names the permission "jobs:write"

  Scenario: Answer GET on the MCP endpoint with 405
    Given the MCP endpoint is mapped at "/cronlyn/mcp"
    When an authenticated client sends GET "/cronlyn/mcp"
    Then the request is refused with HTTP 405
    And the response allows only POST

  Scenario: Reject unauthenticated MCP clients
    Given the MCP endpoint is mapped at "/cronlyn/mcp"
    When a client sends an MCP request without valid credentials
    Then the request is refused with HTTP 401

  Scenario: Simulate an action before running it
    Given the agent has the permission "jobs:write"
    When the agent calls "schedule_job" for "send-reminder" with the cron "0 9 * * 1-5" and dryRun=true
    Then nothing is scheduled
    And the response lists the next 5 occurrences and the validation result

  Scenario: Schedule a recurring job
    Given the agent has the permission "jobs:write"
    When the agent calls "schedule_job" for "send-reminder" with the cron "0 9 * * 1-5" and dryRun=false
    Then "send-reminder" is scheduled with the cron "0 9 * * 1-5"
    And the audit log records the authenticated caller's identity, the tool, the arguments and the result

  Scenario: Schedule a recurring job with its own name and an interval
    Given the current time is 2026-12-04T10:00:00Z
    And the agent has the permission "jobs:write"
    When the agent calls "schedule_job" for "send-reminder" with the recurring job name "reminder-42", the schedule { "interval": "00:45:00" } and the payload { "userId": 42 }
    Then the response says "created"
    And the recurring job "reminder-42" runs "send-reminder" every 45 minutes with the payload { "userId": 42 }
    When the agent calls "schedule_job" for "send-reminder" with the recurring job name "reminder-42", the schedule { "interval": "00:45:00" } and the payload { "userId": 42 }
    Then the response says "unchanged"

  Scenario: A dry run lists the occurrences a calendar leaves
    Given the current time is 2026-12-23T12:00:00Z
    And the calendar "be-holidays" holds 2026-12-25 and 2027-01-01
    And the agent has the permission "jobs:write"
    When the agent calls "schedule_job" for "send-reminder" with the schedule { "cron": "0 9 * * *", "skipOn": "be-holidays" } and dryRun=true
    Then nothing is scheduled
    And the response lists the occurrences 2026-12-24T09:00:00Z, 2026-12-26T09:00:00Z, 2026-12-27T09:00:00Z, 2026-12-28T09:00:00Z and 2026-12-29T09:00:00Z

  Scenario: An agent cannot move a recurring job name to another job type
    Given the agent has the permission "jobs:write"
    And the recurring job "customer-42" runs "send-reminder" with cron "0 6 * * *"
    When the agent calls "schedule_job" for "generate-report" with the recurring job name "customer-42" and the schedule { "cron": "0 6 * * *" }
    Then the call is refused with code "CRN-RECURRING-CONFLICT"
    And the recurring job "customer-42" still runs "send-reminder"

  Scenario: List the recurring jobs of a job type with their schedule and pause
    Given the current time is 2026-12-04T10:00:00Z
    And the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    And the recurring job "sync-customer-43" runs "sync-customer" with cron "0 7 * * *"
    And the recurring job "nightly-report-eu" runs "nightly-report" with cron "0 2 * * *"
    And the recurring job "sync-customer-43" is paused with the reason "Customer offboarding"
    When the agent calls "list_recurring_jobs" for "sync-customer"
    Then the response lists these recurring jobs, and no next cursor:
      | name             | job           | schedule             | source  | next due             | paused | reason               |
      | sync-customer-42 | sync-customer | {"cron":"0 6 * * *"} | Runtime | 2026-12-05T06:00:00Z | false  |                      |
      | sync-customer-43 | sync-customer | {"cron":"0 7 * * *"} | Runtime | 2026-12-05T07:00:00Z | true   | Customer offboarding |

  Scenario: An agent removes a recurring job added at runtime, after a dry run
    Given the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    And the agent has the permission "jobs:write"
    When the agent calls "remove_recurring_job" for "sync-customer-42" with dryRun=true
    Then the call succeeds
    And "sync-customer-42" is still stored as a recurring job
    When the agent calls "remove_recurring_job" for "sync-customer-42"
    Then the call succeeds
    And "sync-customer-42" is removed from the recurring jobs

  Scenario: Removing a recurring job can require approval
    Given the recurring job "sync-customer-42" runs "sync-customer" with cron "0 6 * * *"
    And the security requires approval for the action "Unschedule"
    And the agent has the permission "jobs:write"
    When the agent calls "remove_recurring_job" for "sync-customer-42"
    Then the tool returns an approval request id
    And "sync-customer-42" is still stored as a recurring job

  Scenario: An agent cannot remove a recurring job declared in code
    Given "nightly-report" runs with cron "0 2 * * *"
    And the agent has the permission "jobs:write"
    When the agent calls "remove_recurring_job" for "nightly-report"
    Then the call is refused with code "CRN-RECURRING-DECLARED"
    And "nightly-report" is still stored as a recurring job

  Scenario: A schedule with a member Cronlyn does not know is refused
    Given the agent has the permission "jobs:write"
    When the agent calls "schedule_job" for "send-reminder" with the schedule { "cron": "0 9 * * *", "misfireThreshold": "00:15:00" }
    Then the call is refused with code "CRN-INVALID-REQUEST"
    And nothing is scheduled

  Scenario: Retry a dead-lettered job
    Given "sync-invoices" is dead-lettered
    And the agent has the permission "jobs:write"
    When the agent calls "retry_job" for "sync-invoices"
    Then a new attempt is enqueued
    And the audit log records the authenticated caller's identity, the tool, the arguments and the result

  Scenario: Delete a job
    Given "sync-invoices" is dead-lettered
    And the agent has the permission "jobs:delete"
    When the agent calls "delete_job" for "sync-invoices"
    Then the job no longer exists
    And the audit log records the authenticated caller's identity, the tool, the arguments and the result

  Scenario: Retry many dead-lettered jobs in one call
    Given these dead-lettered jobs:
      | job                   | dead-lettered at     |
      | sync-invoices         | 2026-12-04T10:00:00Z |
      | sync-invoices         | 2026-12-04T12:00:00Z |
      | send-invoice-reminder | 2026-12-04T12:10:00Z |
      | sync-invoices         | 2026-12-04T12:30:00Z |
    And the agent has the permission "jobs:write"
    When the agent calls "retry_jobs" for "sync-invoices" created between 11:00 and 13:00 with dryRun=true
    Then nothing is retried and the response lists the 2 jobs that would be
    When the agent calls "retry_jobs" for "sync-invoices" created between 11:00 and 13:00 with dryRun=false
    Then 2 jobs are replayed with a fresh retry budget
    And the other dead-lettered jobs are left as they are
    And each replay is recorded in the audit log with the agent's identity

  Scenario: A bulk retry counts one change per job it may replay
    Given 3 "sync-invoices" jobs are dead-lettered
    And the security allows 2 changes per minute per caller
    And the agent has the permission "jobs:write"
    When the agent calls "retry_jobs" for "sync-invoices"
    Then the call is refused with code "CRN-RATE-LIMITED"
    And no job is replayed

  Scenario: Retry at most one page of dead-lettered jobs per call
    Given 60 "sync-invoices" jobs are dead-lettered
    And the agent has the permission "jobs:write"
    When the agent calls "retry_jobs" for "sync-invoices"
    Then 50 jobs are replayed and the response has a cursor for the next page
    When the agent calls "retry_jobs" with that cursor
    Then the other 10 jobs are replayed and the response has no next cursor

  @v2
  Scenario: Pause a queue
    Given "send-newsletter" runs on the queue "emails"
    And the agent has the permission "jobs:write"
    When the agent calls "pause_queue" for the queue "emails"
    Then the queue "emails" is paused
    And the audit log records the authenticated caller's identity, the tool, the arguments and the result

  Scenario: Cap the changes an agent makes per minute
    Given the current time is 2026-12-04T10:00:00Z
    And the security allows 2 changes per minute per caller
    And the agent has the permission "jobs:write"
    When the agent calls "pause_queue" for the queue "emails" 3 times
    Then the last call is refused with code "CRN-RATE-LIMITED" and the queue "emails" was changed 2 times
    And the refusal is recorded in the audit log with the agent's identity
    When the clock advances to 2026-12-04T10:01:00Z
    And the agent calls "pause_queue" for the queue "emails"
    Then the call succeeds

  Scenario: Backfill a past range, after a dry run
    Given the current time is 2026-12-04T10:00:00Z
    And "hourly-sync" runs with cron "0 * * * *"
    And the agent has the permission "jobs:write"
    When the agent calls "backfill_job" for "hourly-sync" from 2026-12-04T05:00:00Z to 2026-12-04T08:00:00Z with dryRun=true
    Then the response lists 4 occurrences and 0 created
    And "hourly-sync" has no execution
    When the agent calls "backfill_job" for "hourly-sync" from 2026-12-04T05:00:00Z to 2026-12-04T08:00:00Z with dryRun=false
    Then the response lists 4 occurrences and 4 created
    And the audit log records the backfill of "hourly-sync" by the agent

  Scenario: Require human approval for destructive actions
    Given the security requires approval for the action "Delete"
    And the agent has the permission "jobs:delete"
    When the agent calls "delete_job" for "nightly-report"
    Then the job is not deleted
    And an approval request is created and shown in the dashboard
    And the tool returns the approval request id

  @v2
  Scenario: A used approval cannot be redeemed again
    Given the security requires approval for the action "Pause"
    And the agent has the permission "jobs:write"
    And a user approved the agent's call to "pause_job" for the recurring job "nightly-report"
    When the agent repeats the call with the approval request id
    Then "nightly-report" is paused
    When the agent repeats the call with the approval request id
    Then the call is refused with code "CRN-APPROVAL-INVALID"

  @v2
  Scenario: An approval belongs to the agent that asked for it
    Given the security requires approval for the action "Pause"
    And the agent has the permission "jobs:write"
    And a user approved the agent's call to "pause_job" for the recurring job "nightly-report"
    When another agent with the permission "jobs:write" repeats the call with the approval request id
    Then the call is refused with code "CRN-APPROVAL-INVALID"
    And "nightly-report" is not paused

  @v2
  Scenario: An approval is good only for the arguments it approved
    Given the security requires approval for the action "Pause"
    And the agent has the permission "jobs:write"
    And a user approved the agent's call to "pause_job" for the recurring job "nightly-report"
    When the agent calls "pause_job" for "nightly-report" with resume=true and the approval request id
    Then the call is refused with code "CRN-APPROVAL-INVALID"
    And "nightly-report" is not paused

  @v2
  Scenario: An agent cannot approve its own request
    Given the security requires approval for the action "Pause"
    And the agent has the permission "jobs:write"
    And the agent's identity may also decide approvals
    When the agent calls "pause_job" for the recurring job "nightly-report"
    And the agent's identity approves the request with ApprovalService
    Then the approval is refused with code "CRN-APPROVAL-FORBIDDEN"
    And the approval request is still pending

  Scenario: Only expose allowed job types
    Given the security exposes job types "send-reminder" and "generate-report" only
    And the agent has the permission "jobs:write"
    When the agent calls "schedule_job" for "charge-order"
    Then the call is refused with code "CRN-JOB-NOT-EXPOSED"

  Scenario: Audit every agent action
    Given the agent has the permission "jobs:write"
    When the agent calls "pause_job" for "nightly-report"
    Then the audit log records the authenticated caller's identity, the tool, the arguments and the result

  Scenario: Read one job in full
    Given "sync-invoices" is dead-lettered after 2 attempts
    When the agent calls "get_job" for "sync-invoices"
    Then the response has the state "DeadLettered" and 2 attempts, each with its exception

  Scenario Outline: Show payloads only to agents that can change jobs
    Given "charge-order" was enqueued with the payload {"customer":"jane@example.com"}
    And the agent has the permission "<permission>"
    When the agent calls "get_job" for "charge-order"
    Then the payload reads <payload>

    Examples:
      | permission | payload                         |
      | jobs:read  | [REDACTED]                      |
      | jobs:write | {"customer":"jane@example.com"} |

  Scenario: Show payloads to every reader
    Given payloads are visible with "jobs:read"
    And "charge-order" was enqueued with the payload {"customer":"jane@example.com"}
    And the agent has the permission "jobs:read"
    When the agent calls "get_job" for "charge-order"
    Then the payload reads {"customer":"jane@example.com"}

  Scenario: Page through long execution logs
    Given the execution of "import-catalog" wrote 120 log lines
    When the agent calls "get_execution_logs" for "import-catalog"
    Then at most 50 log lines are returned with a cursor for the next page
    When the agent follows the cursor to the last page
    Then the agent has read the 120 lines once each, oldest first

  Scenario: Keep responses small for the agent's context window
    Given there are 50000 jobs
    When the agent calls "list_jobs"
    Then at most 50 items are returned with a cursor for the next page
    And each item contains only the job id, name, state and the time of its state

  Scenario: List the running jobs with their node
    Given "import-catalog" has been running on node "worker-1" since 2026-12-04T09:58:00Z
    And "sync-invoices" is enqueued
    When the agent calls "list_jobs" with state "Running"
    Then the response lists only "import-catalog", with its start time 2026-12-04T09:58:00Z and the node "worker-1"

  Scenario: Every tool that changes something can require approval
    Given 3 "sync-invoices" jobs are dead-lettered
    And the security requires approval for the action "Retry"
    And the agent has the permission "jobs:write"
    When the agent calls "retry_jobs" for "sync-invoices"
    Then no job is replayed
    And the tool returns an approval request id

  Scenario: Scheduling a job can require approval
    Given the security requires approval for the action "Schedule"
    And the security exposes job types "send-reminder" only
    And the agent has the permission "jobs:write"
    When the agent calls "schedule_job" for "send-reminder"
    Then nothing is scheduled
    And the tool returns an approval request id

  Scenario: Refuse an argument the tool does not declare
    Given 2 "sync-invoices" jobs are dead-lettered
    And the agent has the permission "jobs:write"
    When the agent calls "retry_jobs" with the arguments {"jobNmae":"sync-invoices"}
    Then the call is refused with code "CRN-INVALID-REQUEST" naming "jobNmae"
    And no job is replayed

  Scenario: An argument named in another case cannot pass a change off as a dry run
    Given 2 "sync-invoices" jobs are dead-lettered
    And the security requires approval for the action "Retry"
    And the agent has the permission "jobs:write"
    When the agent calls "retry_jobs" with the arguments {"jobName":"sync-invoices","DryRun":true}
    Then the call is refused with code "CRN-INVALID-REQUEST" naming "DryRun"
    And no job is replayed

  Scenario: An argument named in another case cannot hide the target from an Authorize rule
    Given the security maps the role "ops" to all permissions
    And an Authorize rule refuses jobs in the queue "billing" to users outside the role "finance"
    When an agent in the role "ops" calls "pause_queue" with the arguments {"QUEUE":"default","queue":"billing"}
    Then the call is refused with code "CRN-INVALID-REQUEST" naming "QUEUE"
    And the queue "billing" is not paused

  Scenario: An argument named in another case cannot pass a pause off as a resume
    Given the security requires approval for the action "Pause"
    And the agent has the permission "jobs:write"
    When the agent calls "pause_queue" with the arguments {"queue":"emails","Resume":true}
    Then the call is refused with code "CRN-INVALID-REQUEST" naming "Resume"
    And the queue "emails" is not paused

  Scenario: An unknown job id is reported as not found
    When the agent calls "get_job" for an id that no job has
    Then the call is refused with code "CRN-NOT-FOUND"

  Scenario: A backfill can require approval
    Given the current time is 2026-12-04T10:00:00Z
    And "hourly-sync" runs with cron "0 * * * *"
    And the security requires approval for the action "Trigger"
    And the agent has the permission "jobs:write"
    When the agent calls "backfill_job" for "hourly-sync" from 2026-12-04T05:00:00Z to 2026-12-04T08:00:00Z with dryRun=false
    Then "hourly-sync" has no execution
    And the tool returns an approval request id

  Scenario: An agent cancels a running job
    Given "import-catalog" is running
    And the agent has the permission "jobs:write"
    When the agent calls "cancel_job" for "import-catalog"
    Then the response has the result "Requested"
    And "import-catalog" is cancelled within a second
    And the audit log records the authenticated caller's identity, the tool, the arguments and the result

  Scenario: An agent cancels the waiting jobs that match a filter
    Given 3 "send-newsletter" jobs are enqueued
    And 1 "send-invoice-reminder" job is enqueued
    And the agent has the permission "jobs:write"
    When the agent calls "cancel_jobs" for "send-newsletter"
    Then the 3 "send-newsletter" jobs are cancelled and the response has no next cursor
    And "send-invoice-reminder" is still enqueued

  Scenario: Trigger a recurring job and wait for its outcome
    Given "nightly-report" runs with cron "0 2 * * *" and takes 10 seconds
    And the agent has the permission "jobs:write"
    When the agent calls "trigger_job" for "nightly-report"
    And the agent calls "get_job" for the triggered execution with waitSeconds=30
    Then the response arrives once the execution succeeds, with the state "Succeeded"

  Scenario: A wait that ends before the job returns its current state
    Given "generate-report" is enqueued and takes 60 seconds
    When the agent calls "get_job" for "generate-report" with waitSeconds=5
    Then the response arrives after 5 seconds with the state "Running"

  Scenario: Move a pending job and change its payload, after a dry run
    Given the current time is 2026-12-04T10:00:00Z
    And "send-reminder" is scheduled for 2026-12-04T15:00:00Z with the payload {"text":"Meeting at 4"}
    And the agent has the permission "jobs:write"
    When the agent calls "update_job" for "send-reminder" with runAt 2026-12-04T16:45:00Z, the payload {"text":"Meeting at 5"} and dryRun=true
    Then the response is valid and gives the due time 2026-12-04T16:45:00Z
    And "send-reminder" is still due at 2026-12-04T15:00:00Z
    When the agent calls "update_job" for "send-reminder" with runAt 2026-12-04T16:45:00Z, the payload {"text":"Meeting at 5"} and dryRun=false
    Then "send-reminder" is due at 2026-12-04T16:45:00Z with the payload {"text":"Meeting at 5"}

  Scenario: An agent cannot update a job that has started
    Given "import-catalog" is running
    And the agent has the permission "jobs:write"
    When the agent calls "update_job" for "import-catalog" with runAt 2026-12-04T16:45:00Z
    Then the call is refused with code "CRN-JOB-STATE"

  Scenario: An agent runs an expired job again
    Given "send-otp" expired before it started
    And the agent has the permission "jobs:write"
    When the agent calls "retry_job" for "send-otp"
    Then "send-otp" is enqueued again

  Scenario: An agent cannot replay a succeeded job
    Given "import-catalog" succeeded after 1 attempt
    And the agent has the permission "jobs:write"
    When the agent calls "retry_job" for "import-catalog"
    Then the call is refused with code "CRN-JOB-STATE"

  Scenario: Find the job for an order by tag
    Given the MCP server is configured with default permissions
    And these jobs:
      | job          | tags      |
      | charge-order | order=981 |
      | charge-order | order=982 |
    When the agent calls "list_jobs" with the tags { "order": "981" }
    Then exactly 1 item is returned, the "charge-order" job tagged "order" = "981"

  Scenario: Read a job's tags and run report
    Given the MCP server is configured with default permissions
    And an execution of "import-catalog" tagged "batch" = "2026-12-04" whose attempt 1 reported the summary "Imported 1200 rows, skipped 3" and the metrics "rows" = 1200 and "skipped" = 3
    When the agent calls "get_job" for that execution
    Then the result has the tags { "batch": "2026-12-04" }
    And its attempt 1 has the summary "Imported 1200 rows, skipped 3" and the metrics { "rows": 1200, "skipped": 3 }

  Scenario: Schedule a tagged job and replay jobs by tag
    Given the agent has "jobs:read" and "jobs:write"
    And the job type "charge-order" is exposed to MCP
    When the agent calls "schedule_job" for "charge-order" with the tags { "order": "981" }
    Then the stored job carries the tag "order" = "981"
    When that job is dead-lettered and the agent calls "retry_jobs" with the tags { "order": "981" }
    Then 1 job is replayed

  Scenario: Refuse tags on a recurring schedule
    Given the agent has the permission "jobs:write"
    And the job type "charge-order" is exposed to MCP
    When the agent calls "schedule_job" with the arguments {"jobName":"charge-order","schedule":{"cron":"0 * * * *"},"tags":{"order":"981"}}
    Then the call is refused with code "CRN-INVALID-REQUEST" naming "tags"
    And no job of "charge-order" is stored

  Scenario: List the nodes with their roles and queues
    Given node "api-1" has role "web" and claims the queues "default"
    And node "worker-1" has role "worker" and claims the queues "bulk"
    And "import-catalog" is running on "worker-1"
    When the agent calls "list_nodes"
    Then the response lists "api-1" with role "web", queues "default" and 0 running jobs
    And it lists "worker-1" with role "worker", queues "bulk" and 1 running job

  Scenario: Report what needs attention, most serious first
    Given "sync-invoices" has 2 dead-lettered jobs
    And the queue "emails" is paused with the reason "Mail provider outage"
    And "nightly-report" requires a success within 1 day and last succeeded 2 days ago
    When the agent calls "get_health"
    Then the status is "Unhealthy"
    And the items are, in this order:
      | kind            | target         | message contains               |
      | Failing         | sync-invoices  | sync-invoices is failing       |
      | NoRecentSuccess | nightly-report | has not succeeded for 24 hours |
      | DeadLettered    | sync-invoices  | 2 dead-lettered jobs           |
      | QueuePaused     | emails         | Mail provider outage           |

  Scenario: Describe the payload of each job type
    Given "send-reminder" takes a payload with a string "text" and an integer "userId"
    And the security exposes job types "send-reminder" only
    When the agent calls "list_job_types"
    Then "send-reminder" is listed as exposed with a JSON schema requiring "text" as a string and "userId" as an integer

  Scenario: An agent pauses a recurring job with a reason
    Given "nightly-report" runs with cron "0 2 * * *"
    And the agent has the permission "jobs:write"
    When the agent calls "pause_job" for "nightly-report" with the reason "Waiting for the schema migration"
    And the agent calls "list_job_types"
    Then the schedule "nightly-report" is listed as paused with the reason "Waiting for the schema migration"
    And the audit log records the reason with the pause
