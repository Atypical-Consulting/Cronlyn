@node
Feature: Node.js jobs
  As a developer whose batch and glue code is written in JavaScript or TypeScript
  I want to run a Node.js script as a Cronlyn job
  So that it gets retries, timeouts, schedules, alerts and the dashboard like any job

  # Scenarios run node on dependency-free scripts from tests/Cronlyn.Specs/Fixtures/node,
  # and use a FakeTimeProvider for timeouts.

  Scenario: Run a Node.js script as a job
    Given a Node.js job "hello" runs the script "hello.mjs" that prints "hello from node" and exits with 0
    When the job "hello" runs
    Then the job is "Succeeded"
    And the execution logs contain the line "hello from node"
    And the process started is "node" with the full path of "hello.mjs" as its only argument

  Scenario: Pass the payload on standard input and the job identity in the environment of a Node.js script
    Given a Node.js job "echo-payload" runs the script "echo-payload.mjs" that prints its standard input and the CRONLYN_ variables
    When the job "echo-payload" is enqueued with the payload {"since": "2026-12-01", "region": "EU"}
    And the job runs
    Then the execution logs contain the line 'stdin: {"since": "2026-12-01", "region": "EU"}'
    And the execution logs contain the job id, the job name "echo-payload" and the attempt 1

  Scenario: A payload never becomes an argument or a flag of node
    Given a Node.js job "echo-payload" runs the script "echo-payload.mjs"
    When the job "echo-payload" is enqueued with the payload {"since": "x; rm -rf /", "flags": "--inspect"}
    And the job runs
    Then the process started is "node" with the full path of "echo-payload.mjs" as its only argument
    And the execution logs contain the line 'stdin: {"since": "x; rm -rf /", "flags": "--inspect"}'

  Scenario: An uncaught error fails the attempt with its stack trace
    Given a Node.js job "broken" runs the script "throw.mjs" that throws the error "TypeError: price is undefined"
    And the job "broken" retries 2 times
    When the job "broken" runs
    Then the attempt fails with code "CRN-SCRIPT-EXIT"
    And the attempt error says the script exited with code 1 and contains "TypeError: price is undefined"
    And the job is retried

  Scenario: An unhandled promise rejection fails the attempt
    Given a Node.js job "rejected" runs the script "reject.mjs" that leaves the promise rejection "fetch failed" unhandled
    When the job "rejected" runs
    Then the attempt fails with code "CRN-SCRIPT-EXIT"
    And the attempt error contains "fetch failed"

  Scenario: A Node.js script reports a summary and metrics
    Given a Node.js job "sync-crm" runs the script "report.mjs" that writes {"summary": "42 contacts synced", "metrics": {"contacts": 42}} to CRONLYN_REPORT
    When the job "sync-crm" runs
    Then the attempt summary is "42 contacts synced"
    And the attempt metric "contacts" is 42

  Scenario: Resolve packages from the node_modules next to the script
    Given a Node.js job "uses-package" runs the script "uses-package.mjs" that imports the local package "greeter" from the node_modules next to it
    When the job "uses-package" runs
    Then the job is "Succeeded"
    And the execution logs contain the line "hello from greeter"

  Scenario: A timeout stops the Node.js script, first gently, then by force
    Given a Node.js job "slow" runs the script "wait-forever.mjs" that writes "stopping" when it receives SIGTERM, then keeps running
    And the job "slow" has a timeout of 30 seconds
    And Node.js jobs give a stopped script 10 seconds to exit
    When the job "slow" runs
    And 30 seconds pass
    Then the script receives SIGTERM
    And the execution logs contain the line "stopping"
    When 10 more seconds pass
    Then the script's process and its child processes are killed
    And the attempt is "TimedOut"

  Scenario: A missing Node.js script fails at startup
    Given a Node.js job "ghost" runs the script "does-not-exist.mjs"
    When the host starts
    Then startup fails with code "CRN-SCRIPT-NOT-FOUND"
    And the error names the full path of "does-not-exist.mjs"

  Scenario: A missing node fails the attempt with a fix
    Given Node.js jobs use the executable "/no/such/node"
    And a Node.js job "hello" runs the script "hello.mjs"
    When the job "hello" runs
    Then the attempt fails with code "CRN-SCRIPT-NOT-FOUND"
    And the attempt error names "/no/such/node" and says to install Node.js or set node.NodePath

  Scenario: An agent schedules a Node.js job by name but cannot choose its script
    Given the MCP server exposes the job "sync-crm"
    And "sync-crm" is a Node.js job running the script "hello.mjs"
    When an agent calls "schedule_job" for "sync-crm" with the arguments {"payload": {"since": "2026-12-01"}, "script": "/tmp/evil.mjs"}
    Then the call is refused with code "CRN-INVALID-REQUEST" naming the member "script"
    And no job is created
