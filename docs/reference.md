# Reference

## Errors

Every Cronlyn error is a `CronlynException` with:

| Member | Content |
| --- | --- |
| `Code` | A stable code, such as `CRN-SCHED-AMBIGUOUS`, safe to handle in code |
| `Message` | A message for humans |
| `Fix` | A suggested fix |
| `HelpLink` | `https://cronlyn.dev/errors/<code>` |

| Code | Raised when | Page |
| --- | --- | --- |
| `CRN-SCHED-AMBIGUOUS` | A natural-language schedule is ambiguous; the error proposes at least two alternatives | [Scheduling](scheduling.md#natural-language-schedules) |
| `CRN-SCHED-UNRECOGNIZED` | The rules do not recognize a natural-language schedule and no LLM is configured | [Scheduling](scheduling.md#natural-language-schedules) |
| `CRN-PAYLOAD-NO-MIGRATION` | A stored payload has no migration path to the current version | [Jobs](jobs.md#payload-versioning) |
| `CRN-LLM-INVALID-OUTPUT` | Every structured-output attempt was invalid; the job moves to `DeadLettered` | [LLM jobs](llm-jobs.md#invalid-structured-output) |
| `CRN-LLM-BUDGET-EXCEEDED` | An execution used its whole token budget; the job moves to `DeadLettered` | [LLM jobs](llm-jobs.md#token-budget-per-execution) |
| `CRN-LLM-RATE-LIMITED` | A job was throttled by the provider for more than 1 hour in total; the job moves to `DeadLettered` | [LLM jobs](llm-jobs.md#provider-rate-limits-http-429) |
| `CRN-LLM-TOOL-NOT-ALLOWED` | `AsAIFunction` was called on a job type not allowed as a tool (`job.AllowAsTool`) | [LLM jobs](llm-jobs.md#jobs-as-tools-for-an-llm) |
| `CRN-MCP-FORBIDDEN` | An agent called a tool without the permission (the error names it), or on a job an `Authorize` rule refuses; audited | [MCP server](mcp.md#permissions) |
| `CRN-MCP-JOB-NOT-EXPOSED` | An agent tried to schedule a job type not exposed to MCP | [MCP server](mcp.md#exposed-job-types) |
| `CRN-APPROVAL-FORBIDDEN` | A user without `approvals:decide`, or refused by an `Authorize` rule, tried to approve or reject a request (v2); the request stays pending; audited | [Security](security.md#rules-for-single-jobs) |

## Analyzers

The analyzers ship inside the `Cronlyn` package.

| Id | Severity | Reports | Code fix |
| --- | --- | --- | --- |
| `CRN001` | Error | Two jobs with the same name, for example `Duplicate job name 'send-welcome-email'` | |
| `CRN010` | Error | An invalid cron expression, for example `Invalid cron expression, hour must be 0-23` | |
| `CRN020` | Warning | An async call in a job that does not pass the `CancellationToken` although the method accepts one | Adds the token to the call |
| `CRN030` | Error | A payload type that is not JSON-serializable, for example a `Stream` property | |
| `CRN031` | Error | A payload passed to `EnqueueAsync<TJob>` or `ScheduleAsync<TJob>` that does not match the job's payload type | |

## Telemetry names

| Kind | Name |
| --- | --- |
| `ActivitySource` | `Cronlyn` |
| `Meter` | `Cronlyn` |
| Metrics | `cronlyn.jobs.executed`, `cronlyn.jobs.failed`, `cronlyn.jobs.duration`, `cronlyn.queue.depth` |
| Metric tags | `cronlyn.job.name`, `cronlyn.queue.name` |
| Log scope properties | `JobId`, `JobName`, `Attempt` |
| Health checks | `cronlyn-storage`; `cronlyn-job:<name>` for each job with `RequireSuccessWithin` |
| Health check tag | `cronlyn` |
| LLM span attributes | `gen_ai.request.model`, `gen_ai.response.model`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`; with `RecordContent`, `gen_ai.input.messages` and `gen_ai.output.messages` |
| LLM attempt metadata | `llm.alias`, `llm.model`, `llm.input_tokens`, `llm.output_tokens`, `llm.fallback` |
| Log events | `CostLimitReached` (warning) |

## Defaults

| Setting | Default |
| --- | --- |
| Retry policy | 5 attempts, exponential from 2 seconds, ±20% jitter, every exception retried |
| Timeout | None |
| Time-to-live | None |
| Misfire policy | `RunOnce` |
| Misfire threshold | An occurrence more than 1 minute late is misfired |
| Workers per node (`cronlyn.Node.Workers`) | 5 per processor, at most 20 |
| Node polling and heartbeat interval | 1 second |
| Overlap policy | `Skip` |
| Queue | `default` |
| Cron time zone | UTC |
| Idempotency window | 24 hours |
| Finished execution retention | 30 days, every final state except `DeadLettered` |
| Dead node delay | 60 seconds without a heartbeat |
| Shutdown grace period | The host's `HostOptions.ShutdownTimeout` |
| Dashboard path | `/cronlyn`, local requests only until `cronlyn.Security` is configured |
| Dashboard refresh | Every second: an open page reads the storage again |
| MCP endpoint | `/cronlyn/mcp`, authentication required, read-only (`jobs:read`) until `cronlyn.Security` is configured |
| Permissions with `cronlyn.Security` | Only those of the rules a user matches; none implied |
| Secrets in the dashboard | Redacted for every user (logs, attempt errors, audit page) |
| MCP page size | 50 items (`list_jobs`, `get_execution_logs`, `list_approvals`, `retry_jobs`) |
| Dashboard page size | 50 items (executions list, audit log) |
| Approver role without `cronlyn.Security` (v2) | `CronlynApprover` |
| API key scheme | `CronlynApiKey`; keys in `Authorization: Bearer` or `X-Api-Key`; audit actor `api-key:<name>` |
| OIDC preset cookie | `cronlyn.<scheme>`, HTTP-only, `SameSite=Lax`, 8 hours, sliding |
| Approval timeout (v2) | None: a request without a timeout never expires |
| Fan-in policy (v2) | `AllMustSucceed` |
| Published workflow events kept (v2) | The finished-execution retention, 30 days |
| Structured-output retries | 2 |
| Throttling limit for HTTP 429 | 1 hour in total |
| Model fallback | After 3 consecutive attempts with the provider unavailable (HTTP 429 and invalid output excluded) |
| LLM prompt and response in traces | Off |
| LLM job mode (v2) | `Realtime`; with `Batch`, a batch window of 10 minutes |

## Configuration keys

| Key | Content |
| --- | --- |
| `<section>:<name>:Hash` | An API key's SHA-256, 64 hex digits (`CronlynApiKeys.Hash`); the section is the one given to `s.AddApiKeys`, for example `Cronlyn:ApiKeys` |
| `<section>:<name>:Permissions` | Its permissions: an array, or one comma- or space-separated string of `jobs:read`, `jobs:write`, `jobs:delete`, `approvals:decide`, `audit:read` |

## Documentation for coding assistants

Cronlyn gives coding assistants what they need to use it correctly the first time:

- **[`llms.txt`](llms.txt)**: an index of every documentation page with a one-line description, in the [llmstxt.org](https://llmstxt.org) format. It lives in the `docs` folder next to the pages, and the specs check that it lists every page.
- **`AGENTS.md` at the root of the `Cronlyn` NuGet package**: the main patterns and anti-patterns, available offline wherever the package is installed.
- **Compiled samples**: the specs compile every C# code block in this documentation, the repository README and the package READMEs shown on nuget.org against the current source.

## Project template (v2)

`dotnet new cronlyn-worker` creates a worker project with a sample job, SQLite storage, the dashboard and the MCP server. After `dotnet run`, the dashboard answers local requests at `/cronlyn`. Its launch profile runs the app in the `Development` environment, where ASP.NET Core serves the static web assets the dashboard needs (its stylesheet and Blazor's script) from the build output; in other environments they are served from the published output (`dotnet publish`).
