@python
Feature: Python jobs
  As a developer whose batch work is written in Python
  I want to run a Python script as a Cronlyn job
  So that it gets retries, timeouts, schedules, alerts and the dashboard like any job

  # Scenarios run python3 on stdlib-only scripts from tests/Cronlyn.Specs/Fixtures/python,
  # with python.Interpreter set to python3, and a FakeTimeProvider for timeouts.

  Background:
    Given Python jobs use the interpreter "python3"

  Scenario: Run a Python script as a job
    And a Python job "hello" runs the script "hello.py" that prints "hello from python" and exits with 0
    When the job "hello" runs
    Then the job is "Succeeded"
    And the execution logs contain the line "hello from python"

  Scenario: Pass the payload on standard input and the job identity in the environment
    And a Python job "echo-payload" runs the script "echo_payload.py" that prints its standard input and the CRONLYN_ variables
    When the job "echo-payload" is enqueued with the payload {"path": "positions.parquet", "region": "EU"}
    And the job runs
    Then the execution logs contain the line 'stdin: {"path": "positions.parquet", "region": "EU"}'
    And the execution logs contain the job id, the job name "echo-payload" and the attempt 1
    And the process was started with no argument other than the script path

  Scenario: A payload never becomes a command line argument
    And a Python job "echo-payload" runs the script "echo_payload.py"
    When the job "echo-payload" is enqueued with the payload {"path": "x; rm -rf /", "flags": "--help"}
    And the job runs
    Then the process was started with no argument other than the script path
    And the execution logs contain the line 'stdin: {"path": "x; rm -rf /", "flags": "--help"}'

  Scenario: Use uv by default
    And Python jobs use the default runner
    And a Python job "hello" runs the script "hello.py"
    When the job "hello" runs
    Then the process started is "uv" with the arguments "run", "--script" and the full path of "hello.py"

  Scenario: Standard error lines are logged as warnings
    And a Python job "noisy" runs the script "noisy.py" that writes "careful" to standard error and exits with 0
    When the job "noisy" runs
    Then the job is "Succeeded"
    And the execution logs contain the warning line "careful"

  Scenario: A non-zero exit code fails the attempt and the retry policy applies
    And a Python job "broken" runs the script "fail.py" that writes "KeyError: 'price'" to standard error and exits with 3
    And the job "broken" retries 2 times
    When the job "broken" runs
    Then the attempt fails with code "CRN-SCRIPT-EXIT"
    And the attempt error says the script exited with code 3 and contains "KeyError: 'price'"
    And the job is retried

  Scenario: Report a summary and metrics
    And a Python job "import-prices" runs the script "report.py" that writes {"summary": "Imported 1200 prices", "metrics": {"rows": 1200, "skipped": 3}} to CRONLYN_REPORT
    When the job "import-prices" runs
    Then the attempt summary is "Imported 1200 prices"
    And the attempt metric "rows" is 1200
    And the attempt metric "skipped" is 3

  Scenario: An invalid run report is logged and leaves the outcome unchanged
    And a Python job "bad-report" runs the script "bad_report.py" that writes "not json" to CRONLYN_REPORT and exits with 0
    When the job "bad-report" runs
    Then the job is "Succeeded"
    And the attempt has no summary and no metrics
    And the execution logs contain a warning that the run report of "bad-report" is not valid JSON

  Scenario: A timeout stops the script, first gently, then by force
    And a Python job "slow" runs the script "sleep_forever.py" that writes "stopping" when it receives SIGTERM, then keeps running
    And the job "slow" has a timeout of 30 seconds
    And Python jobs give a stopped script 10 seconds to exit
    When the job "slow" runs
    And 30 seconds pass
    Then the script receives SIGTERM
    And the execution logs contain the line "stopping"
    When 10 more seconds pass
    Then the script's process and its child processes are killed
    And the attempt is "TimedOut"

  Scenario: Cancel a running Python job
    And a Python job "slow" runs the script "sleep_forever.py" that exits with 0 when it receives SIGTERM
    And the job "slow" is running
    When the job "slow" is cancelled
    Then the script receives SIGTERM
    And the job is "Cancelled"
    And no process of the job is left running

  Scenario: A node shutting down releases a running Python job
    And a Python job "slow" runs the script "sleep_forever.py" that ignores SIGTERM
    And the job "slow" is running on node "node-1"
    When "node-1" shuts down and its shutdown timeout elapses
    Then the script's process and its child processes are killed
    And the job is released for another node
    And the released attempt does not count toward the retry policy

  Scenario: A missing script fails at startup
    And a Python job "ghost" runs the script "does_not_exist.py"
    When the host starts
    Then startup fails with code "CRN-SCRIPT-NOT-FOUND"
    And the error names the full path of "does_not_exist.py"

  Scenario: A missing interpreter fails the attempt with a fix
    And Python jobs use the interpreter "/no/such/python"
    And a Python job "hello" runs the script "hello.py"
    When the job "hello" runs
    Then the attempt fails with code "CRN-SCRIPT-NOT-FOUND"
    And the attempt error names "/no/such/python" and says to install uv or set python.Interpreter

  Scenario: An agent schedules a Python job by name but cannot choose its script
    And the MCP server exposes the job "risk-report"
    And "risk-report" is a Python job running the script "hello.py"
    When an agent calls "schedule_job" for "risk-report" with the arguments {"payload": {"region": "EU"}, "script": "/tmp/evil.py"}
    Then the call is refused with code "CRN-INVALID-REQUEST" naming the member "script"
    And no job is created
