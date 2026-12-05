# Python jobs

Batch work is often written in Python: a risk report with pandas, a reconciliation, a price import. `Cronlyn.Scripts` runs a Python script as an ordinary Cronlyn job, one process per execution, so it gets what every job gets: retries, timeouts, cancellation, schedules and calendars, alerts, tags, the dashboard, the MCP server and the HTTP API.

```bash
dotnet add package Cronlyn.Scripts
```

## Register a Python job

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddPython();
    cronlyn.AddPythonJob("risk-report", "jobs/risk_report.py", job =>
    {
        job.RunOn("0 18 * * 1-5", "Europe/Brussels");
        job.Timeout = TimeSpan.FromMinutes(20);
    });
});
```

`AddPythonJob` takes the job's name, the script's path and the same options delegate as [`AddJob`](jobs.md#registration): schedules, retries, timeout, queue, concurrency. A relative path resolves against the host's `ContentRootPath`, which is also the script's working directory. The job has no payload type: enqueue it by name with any JSON payload, or none.

At startup, every registered script must exist: a missing one stops the host with `CRN-SCRIPT-NOT-FOUND`, naming the script's full path.

## uv or an interpreter

By default the script runs with [uv](https://docs.astral.sh/uv/guides/scripts/): the process started is `uv run --script <full path>`. The script declares its own dependencies inline ([PEP 723](https://peps.python.org/pep-0723/)), uv resolves and caches them, and Cronlyn never manages a virtual environment.

```python
# /// script
# dependencies = ["pandas>=2.2"]
# ///
```

`AddPython` sets how scripts run, for every Python job of the app:

| Option | Default | Meaning |
| --- | --- | --- |
| `Interpreter` | `null` | A Python executable (`/opt/venv/bin/python`). Set, the process started is `<Interpreter> <full path>`, without uv |
| `UvPath` | `"uv"` | The uv executable, looked up on `PATH` |
| `StopGracePeriod` | 10 seconds | How long a stopped script has to exit before its process tree is killed (see [Stopping](#stopping)) |

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddPython(python => python.Interpreter = "/opt/venv/bin/python");
    cronlyn.AddPythonJob("import-prices", "jobs/import_prices.py");
});
```

The interpreter is not checked at startup. When uv or the interpreter cannot be started, the attempt fails with `CRN-SCRIPT-NOT-FOUND`, whose message names the command and says to install uv or set `python.Interpreter`; the retry policy applies, so an image fixed meanwhile recovers on the next attempt.

## The script's contract

This contract is the same for every script job, whatever its runtime: [Node.js jobs](node-jobs.md) follow it too.

```python
# /// script
# dependencies = ["pandas>=2.2"]
# ///
import json, os, sys
import pandas as pd

payload = json.load(sys.stdin)                 # the job's payload, as JSON on standard input
df = pd.read_parquet(payload["path"])
print(f"{len(df)} positions")                  # each line becomes an execution log line

with open(os.environ["CRONLYN_REPORT"], "w") as f:   # optional run report
    json.dump({"summary": f"{len(df)} positions", "metrics": {"positions": len(df)}}, f)
# exit code 0: Succeeded; anything else: the attempt fails and the retry policy applies
```

| Channel | Content |
| --- | --- |
| Arguments | None but the script's path (after `run --script` under uv). The payload never becomes an argument |
| Standard input | The payload's JSON in UTF-8, or `null` without a payload, then closed |
| Environment | The host's environment, plus `CRONLYN_JOB_ID`, `CRONLYN_JOB_NAME`, `CRONLYN_ATTEMPT`, `CRONLYN_REPORT` and `PYTHONUNBUFFERED=1`, so lines reach the logs as they are printed |
| Standard output | Each line is an execution log line at `Information` |
| Standard error | Each line is an execution log line at `Warning` |
| Exit code | `0`: the attempt succeeds. Any other code fails it with `CRN-SCRIPT-EXIT`, whose message gives the exit code and the last 20 lines of standard error |

Log lines are cut at 4,000 characters. They appear in the dashboard, in `get_execution_logs` and in your logging pipeline, redacted when shown, like any job's [logs](observability.md#logs). The execution's span carries the exit code as the tag `cronlyn.script.exit_code`.

### Run report

`CRONLYN_REPORT` names a file that does not exist yet. If the script writes it, Cronlyn reads it after the process exits, whatever the exit code, and applies it as the attempt's [run report](jobs.md#run-report):

```json
{"summary": "Imported 1200 prices", "metrics": {"rows": 1200, "skipped": 3}}
```

Both members are optional, and the run report's rules hold: the summary is redacted and cut to 1,000 characters, at most 20 metrics with valid names. A file that is not valid JSON, or a metric the rules refuse, logs a warning and leaves the outcome as the exit code decided. The file is deleted afterwards.

## Stopping

On a [timeout](execution.md#timeouts), a [cancellation](execution.md#cancellation), or a [shutdown](execution.md#graceful-shutdown) once the host's `ShutdownTimeout` has elapsed, Cronlyn sends `SIGTERM` to the script, waits up to `StopGracePeriod` (on the registered `TimeProvider`), then kills the process and its children. The attempt then ends as any job's would: `TimedOut` (and retried), `Cancelled`, or released for another node without counting toward the retry policy.

Cronlyn kills the process tree only while the script's own process is still running: a script that ignores `SIGTERM` past `StopGracePeriod` leaves no orphan. Once the script has exited, on its own or on `SIGTERM`, the children it started are no longer in its tree, and Cronlyn leaves them running: a script that starts background processes must stop them, and wait for them, before it exits, whether it succeeds, fails or is stopped.

On Windows there is no `SIGTERM`: a stop kills the process tree at once.

## Security

The script's path is fixed in code. The MCP server and the HTTP API enqueue a Python job by name with a payload, under the usual [permissions and exposed job types](security.md), and that payload reaches the script on standard input only, never as an argument or a path. A call that tries to choose the script, such as `schedule_job` with a `script` member, is refused with `CRN-INVALID-REQUEST`.

## Deployment

The host needs uv on its `PATH` (or at `UvPath`), or the Python set in `Interpreter`, with the script files next to the app (copy them to the output, or into the container image). uv downloads each script's dependencies on first use and caches them: give it network access to your package index, or warm its cache in the image.

A Python job costs a process start per execution, plus its imports (about half a second with pandas), which batch jobs do not notice.
