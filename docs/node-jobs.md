# Node.js jobs

Glue and batch work is often written in JavaScript or TypeScript: webhooks to replay, an export from a SaaS API through its npm SDK, a Playwright scraper, a report builder. `Cronlyn.Scripts` runs a Node.js script as an ordinary Cronlyn job, one `node` process per execution, so it gets what every job gets: retries, timeouts, cancellation, schedules and calendars, alerts, tags, the dashboard, the MCP server and the HTTP API.

A Node.js job follows the same script contract as a [Python job](python-jobs.md#the-scripts-contract), run by the same runner: payload on standard input, output in the logs, exit code as the outcome, an optional run report, and `SIGTERM` then a kill on a stop. This page covers what is specific to Node.

```bash
dotnet add package Cronlyn.Scripts
```

## Register a Node.js job

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddNodeJs();
    cronlyn.AddNodeJsJob("sync-crm", "jobs/sync-crm.mjs", job =>
    {
        job.RunOn("*/15 * * * *");
        job.Timeout = TimeSpan.FromMinutes(5);
    });
});
```

`AddNodeJsJob` takes the job's name, the script's path and the same options delegate as [`AddJob`](jobs.md#registration): schedules, retries, timeout, queue, concurrency. A relative path resolves against the host's `ContentRootPath`, which is also the script's working directory. The job has no payload type: enqueue it by name with any JSON payload, or none.

At startup, every registered script must exist: a missing one stops the host with `CRN-SCRIPT-NOT-FOUND`, naming the script's full path.

`AddNodeJs` sets how scripts run, for every Node.js job of the app, through `NodeJsOptions`:

| Option | Default | Meaning |
| --- | --- | --- |
| `NodePath` | `"node"` | The Node.js executable, looked up on `PATH` (`/opt/node22/bin/node`) |
| `StopGracePeriod` | 10 seconds | How long a stopped script has to exit before its process tree is killed (see [Stopping](python-jobs.md#stopping)) |

```csharp
cronlyn.AddNodeJs(node => node.NodePath = "/opt/node22/bin/node");
```

## The command

The process started is `<NodePath> <full path>`, through `ProcessStartInfo.ArgumentList`, never a shell. Cronlyn passes no other argument and no flag: `.js`, `.mjs` and `.cjs` scripts run as Node runs them, ES module or CommonJS by their extension and the nearest `package.json`.

Cronlyn runs whatever `node` it finds and checks no version. The specs run on the current LTS.

`node` is not checked at startup. When it cannot be started, the attempt fails with `CRN-SCRIPT-NOT-FOUND`, whose message names `NodePath` and says to install Node.js or set `node.NodePath`; the retry policy applies, so an image fixed meanwhile recovers on the next attempt.

## Dependencies

Cronlyn installs nothing. A script resolves its packages the way Node always does, from the `node_modules` folder next to it or in a folder above it, whatever the working directory. So deployment installs them: a `package.json` and its lock file in the jobs folder, and `npm ci` (or `pnpm install --frozen-lockfile`, or `yarn install --immutable`) in that folder when the image or the release is built.

```text
jobs/
  package.json
  package-lock.json
  node_modules/        <- npm ci at deploy time
  sync-crm.mjs
```

## TypeScript

A `.ts`, `.mts` or `.cts` script runs only on a Node version that strips types by default: 22.18 and 23.6 or later, stable since 24.12 and 25.2 ([Node.js docs](https://nodejs.org/api/typescript.html), checked 2026-12-05). Node ignores `tsconfig.json` and runs only erasable syntax (no `enum`, no `namespace` with code, no parameter properties), and imports name their extension (`import "./crm.ts"`). Cronlyn does not transpile and adds no flag such as `--experimental-strip-types`: on an older Node, compile to JavaScript and register the `.js` file.

## The script's contract

```js
// jobs/sync-crm.mjs: dependencies come from jobs/package.json (npm ci at deploy time)
import { readFileSync, writeFileSync } from "node:fs";
import { syncContacts } from "./crm.mjs";

const payload = JSON.parse(readFileSync(0, "utf8"));   // the job's payload, as JSON on standard input
const count = await syncContacts(payload.since);
console.log(`${count} contacts synced`);                // each stdout/stderr line becomes an execution log line

writeFileSync(process.env.CRONLYN_REPORT,              // optional run report
  JSON.stringify({ summary: `${count} contacts synced`, metrics: { contacts: count } }));
// exit code 0: Succeeded; an uncaught error exits with 1: the attempt fails and the retry policy applies
```

The channels, the run report, the log rules and the span tag `cronlyn.script.exit_code` are the [Python jobs'](python-jobs.md#the-scripts-contract): only the arguments differ (none but the script's path) and no variable is added for Node. Standard input is the payload's JSON, or `null` without a payload; `readFileSync(0, "utf8")` reads it whole.

### Errors and exit codes

- An uncaught exception or an unhandled promise rejection makes Node print the error and its stack to standard error and exit with 1. The attempt fails with `CRN-SCRIPT-EXIT`, whose message gives the exit code and the last 20 lines of standard error, so the stack trace is in the attempt's error.
- `process.exitCode = 2` without `process.exit()` ends with 2 once the event loop is empty: any code other than 0 fails the attempt.
- A script that keeps the event loop alive (an open timer, socket or database pool) never exits on its own. The job's `Timeout` is then the only bound: set one, and close what the script opened.

## Stopping

As for every script job ([Stopping](python-jobs.md#stopping)): on a timeout, a cancellation or a shutdown, the script receives `SIGTERM`, has `StopGracePeriod` to exit, then its process and its children are killed. Node exits at once on `SIGTERM` unless the script listens for it (`process.on("SIGTERM", ...)`). The whole tree is killed only while the script is still running: a script that exits, on its own or on `SIGTERM`, leaves running every child it did not stop, so a script that starts child processes, such as Playwright starting a browser, closes them before it exits (`await browser.close()` in a `finally`).

On Windows there is no `SIGTERM`: a stop kills the process tree at once.

## Security

The script's path is fixed in code. The MCP server and the HTTP API enqueue a Node.js job by name with a payload, under the usual [permissions and exposed job types](security.md), and that payload reaches the script on standard input only, never as an argument, a flag or a path. A call that tries to choose the script, such as `schedule_job` with a `script` member, is refused with `CRN-INVALID-REQUEST`.

## Deployment

The host needs Node.js on its `PATH` (or at `NodePath`), the script files next to the app (copy them to the output, or into the container image), and their `node_modules` installed by `npm ci`. A Node.js job costs a process start per execution, a few tens of milliseconds before the script's own imports, which batch jobs do not notice.
