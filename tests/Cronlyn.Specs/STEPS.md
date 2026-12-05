# Step definitions: ownership and conventions

A step text is bound **exactly once** in this project. Before adding a binding, grep `Steps/` for the text.

## Ownership

| Feature file | Work package | Step file(s) |
| --- | --- | --- |
| `Scheduling.feature` | CORE | `Steps/Core/` |
| `RecurringJobs.feature`, `ScheduleKinds.feature`, `Calendars.feature` | CORE | `Steps/Core/` |
| `ExecutionAndReliability.feature` | CORE | `Steps/Core/` |
| `JobChaining.feature`, v1 scenarios (continuation, compensation) | CORE | `Steps/Core/` |
| `JobChaining.feature`, `@v2` scenarios (fan-out/fan-in) | V2 | `Steps/V2/` |
| `ResultDelivery.feature` | CORE | `Steps/Core/ResultDeliverySteps.cs` |
| `Throughput.feature` (the client-mode scenario: API, `Steps/Api/HttpApiSteps.cs`) | CORE | `Steps/Core/ThroughputSteps.cs` |
| `PollTriggers.feature` | CORE | `Steps/Core/PollTriggerSteps.cs` |
| `FileTriggers.feature`: real temporary folders | CORE | `Steps/Core/FileTriggerSteps.cs` |
| `EventStream.feature` and `EventStreamOnRedis.feature`: `GET /v1/events` on the MCP host (node "api"), jobs run by the scenario's node ("worker"), over the in-memory storage or a Testcontainers Redis; its bindings are scoped to the two features, time moves a second at a time and waits for the API's change reader | API | `Steps/Api/EventStreamSteps.cs` |
| `WebhookTriggers.feature`: signed webhooks that enqueue jobs; it runs on the MCP host | API | `Steps/Api/WebhookSteps.cs` |
| `Observability.feature` (health check: CORE; STORAGE may help with the unreachable provider) | CORE | `Steps/Core/` |
| `StructuredErrors.feature` | CORE | `Steps/Core/` |
| `NaturalLanguageSchedules.feature` | CORE | `Steps/Core/` |
| `JobDiagnosis.feature`, and the debounce, rate-limit, queue-pause, holiday and backfill scenarios of `Scheduling.feature` and `ExecutionAndReliability.feature` | CORE | `Steps/Core/OperationsSteps.cs` (MCP and dashboard steps in their own folders) |
| `JobDefinitionAndRegistration.feature`: DI scopes, fake clock, payload versioning (2 scenarios) | CORE | `Steps/Core/` |
| `JobDefinitionAndRegistration.feature`: source generator, duplicate names, NativeAOT | GEN | `Steps/Generators/` |
| `RoslynAnalyzersAndCodeFixes.feature` | GEN | `Steps/Generators/` |
| `Persistence.feature` | STORAGE | `Steps/Storage/` |
| `MultiNodeCoordination.feature` | STORAGE | `Steps/Storage/` |
| `LLMJobs.feature` | AI | `Steps/AI/` |
| `FailureDiagnosis.feature` | AI | `Steps/AI/` |
| `BatchLLMProcessing.feature` (v2) | AI | `Steps/AI/` |
| `PythonJobs.feature` and `NodeJobs.feature`: real `python3` and `node` processes on `Fixtures/python/` and `Fixtures/node/`; one binding class (`ScriptSteps`) scoped to the two features (`[Scope(Feature = "Python jobs")]`, `[Scope(Feature = "Node.js jobs")]`), so their "N seconds pass" moves the clock without waiting for idle | SCRIPTS | `Steps/Scripts/` |
| `MCPServer.feature` | MCP | `Steps/Mcp/` |
| `HttpApi.feature`: routes, errors, OpenAPI, recurring jobs over HTTP and the remote client (`UseApi`); it runs on the MCP host, whose calendars `CalendarSteps` also configures | API | `Steps/Api/` |
| `Dashboard.feature`, and `DashboardRuns.feature` (`DashboardRunsSteps`: its executions seeded through the storage SPI, a node in client mode so retried jobs stay enqueued, and `StorageProbe.BeforeQueryJobs` holding a bulk run between two pages) | DASH | `Steps/Dashboard/` |
| `DashboardLlmUsage.feature` (`DashboardLlmUsageSteps`: LLM jobs run on the nodes with the scripted chat client through `DashboardCostSteps`, the second job `classify-feedback` registered by `CronlynTestContext.RegisterClassifyFeedback`; "it says" reads the page's empty state when no command palette is open) | DASH | `Steps/Dashboard/` |
| `Security.feature`: permissions shared by the dashboard, MCP and approvals, API keys, OIDC, `Authorize` rules, the local-only shortcut, open-dashboard revalidation (`HardeningSteps`), payload visibility (`PayloadVisibilitySteps`, also used by `Dashboard.feature` and `MCPServer.feature`); also the audit-page rule scenario of `Dashboard.feature` | AUTH | `Steps/Security/` |
| `DurableWorkflows.feature` (v2) | V2 | `Steps/V2/` |
| `ProjectScaffolding.feature` | TEMPLATES | `Steps/Templates/ProjectScaffoldingSteps.cs` |
| `AIReadableDocumentation.feature` | DOCS | `Steps/Docs/` |

Each work package owns its `Steps/<Package>/` folder (add files freely) and may add a partial
`Support/CronlynTestContext.<Package>.cs` for its own scenario state. Existing partials:
`CronlynTestContext.AI.cs` (AI), `CronlynTestContext.Mcp.cs` (MCP), `CronlynTestContext.Compilation.cs` (GEN),
`CronlynTestContext.Security.cs` (AUTH: `ConfigureSecurity` adds to the `cronlyn.AddSecurity(...)` of every node, MCP host and dashboard app
of the scenario; `ApiKeys` is a reloadable configuration for `AddApiKeys`; `McpLogs` captures the MCP host's logs).
The rest of `Support/` and `Steps/Shared/` belongs to CORE; other packages change them additively and say so in their report.

**V2.** `Steps/V2/DurableWorkflowSteps.cs` (DurableWorkflows), `FanOutSteps.cs` (JobChaining `@v2`), `McpApprovalSteps.cs` (the `@v2`
scenario of MCPServer). Scenario state lives in `V2Scenario` (`Steps/V2/WorkflowSupport.cs`, injected by Reqnroll), with `TestWorkflow`, a
workflow that interprets a plan of steps (`step`, `approval`, `event`) and records each step run. The MCP host applies
`context.McpConfiguration` (in `CronlynTestContext.Mcp.cs`) after its defaults, for `RequireApproval`.

## Shared steps

All are regular expressions (anchored with `^...$`). Optional parts are captured as a whole, possibly empty, because Reqnroll drops unmatched groups.

| Pattern | File | Behaviour |
| --- | --- | --- |
| `^the current time is (\S+)$` | `ClockSteps.cs` | Before the nodes start: replaces the clock (any time). After: moves it forward. |
| `^a FakeTimeProvider is registered in DI$` | `ClockSteps.cs` | No-op: every node uses `context.Clock`. |
| `^the clock advances to (\S+)$` (Given and When) | `ClockSteps.cs` | `AdvanceToAsync`: stops at each due job and recurring occurrence, waiting for idle at each stop. |
| `^the clock advances by (\d+) (second\|minute\|hour\|day)s?$` | `ClockSteps.cs` | `AdvanceAsync`, same stepping. |
| `^the clock advances by (\d+) (unit)s?, (\d+) (unit)s? at a time$` | `ClockSteps.cs` | Repeats `AdvanceAsync(step)`. |
| `^the scheduler is running$` | `NodeSteps.cs` | Given: declarative (the node starts lazily). Then: every node is up and not stopping. |
| `^(\d+) nodes are running$` | `NodeSteps.cs` | Sets `NodeCount`; the nodes start lazily, after the remaining Givens. |
| `^"([^"]+)" runs with cron "([^"]+)"((?: in time zone "[^"]+")?)((?: on every node)?)$` | `JobSteps.cs` | Registers the test job with `RunOn(cron, timeZone)`. |
| `^"([^"]+)" is enqueued$` | `JobSteps.cs` | Enqueues by name (default payload from `DefaultPayloads`), sets `LastJobId`, waits for idle. |
| `^a job is enqueued$` | `JobSteps.cs` | `EnqueueOverride` if set, else enqueues `test-job`. |
| `^the job runs$` | `JobSteps.cs` | Enqueues the only registered job (or `test-job`) unless a Given set `LastJobId`; waits for idle. |
| `^"([^"]+)" is dead-lettered((?: after \d+ attempts)?)$` (Given and When) | `JobSteps.cs` | Makes the job throw; registers (`Exponential(n, 1s)`) and enqueues it if it does not exist yet, else uses the latest job of that name; drives the clock until `DeadLettered`. |
| `^"([^"]+)" has run (\d+) times?$` (Given and Then) | `JobAssertionSteps.cs` | Counts recorded `TestRun`s of that name. |
| `^"([^"]+)" has not run$` | `JobAssertionSteps.cs` | Same, 0. |
| `^the job state is "([^"]+)"$` | `JobAssertionSteps.cs` | `JobStateOverride` if set, else the state of `LastJobId`. |
| `^a new attempt is enqueued((?: with attempt number \d+)?)$` | `JobAssertionSteps.cs` | After a replay: attempt N exists or is next. |
| `^the (?:action\|change) is recorded in the audit log$` | `JobAssertionSteps.cs` | Exactly one entry for `context.ExpectedAudit` (action, target; set by the When step that acted), from `code`, succeeded. |
| `^I parse the schedule "([^"]+)"$` | `ScheduleParserSteps.cs` | `IScheduleParser.ParseAsync`; result in `LastResult`, exception in `LastException`. |
| `^an IChatClient is registered for the model alias "([^"]+)"$` | `AgentSteps.cs` | Registers `context.ChatClient` (a `ScriptedChatClient`) as a keyed chat client and the alias through `ConfigureAI`. |
| `^no IChatClient is configured$` | `AgentSteps.cs` | Asserts no chat client was registered. |
| `^the agent has the permission "([^"]+)"$` | `AgentSteps.cs` | Adds to `context.AgentPermissions`. |
| `^the project is compiled$` | `CompilationSteps.cs` | Compiles `context.Sources` with the Cronlyn generator and analyzers into `context.Compilation`. |
| `^these dead-lettered jobs:$` | `BulkRetrySteps.cs` | Table `job \| dead-lettered at`: registers each name (one attempt) and makes it throw, then enqueues each row at its time, in time order, until `DeadLettered`. Rows go to `BulkRetryState.Jobs`. |
| `^(\d+) "([^"]+)" jobs are dead-lettered$` | `BulkRetrySteps.cs` | Same, N jobs at the current time. |
| `^(\d+) jobs are replayed with a fresh retry budget$` | `BulkRetrySteps.cs` | The jobs matching `BulkRetryState.Filter` (set by the When step that replayed) have `RetryBudgetStart` 1 and a second attempt. |
| `^the other dead-lettered jobs are left as they are$` | `BulkRetrySteps.cs` | The others are still `DeadLettered`, attempt 1, budget 0. |
| `^each replay is recorded in the audit log( with the operator's identity\| with the agent's identity)?$` | `BulkRetrySteps.cs` | One `retry` entry per replayed job, from `code`, the dashboard operator or the MCP agent; none for the others. |

## Conventions

**Test jobs.** Scenarios name jobs (`"send-welcome-email"`, `"nightly-report"`). Every name is the same class, `TestJob : IJob<JsonObject?>`,
registered with `context.RegisterJob(name, job => ...)` (typed `JobBuilder<JsonObject?>`, so `LimitConcurrency(1, perKey: p => p!["customerId"]!.ToString())` works).
What a job does is set per name, and read at execution time: `context.Runs.SetBehaviour(name, run => ...)` or `context.Runs.Throw(name, () => new X())`.
Every run is recorded (`context.Runs.Of(name)`: job id, attempt, node, payload, start/end, exception, cancellation token).
Jobs must be registered before the nodes start: register in Given steps.

**Lifecycle.** Given steps are declarative: they add to `CronlynConfiguration`, `ServiceConfiguration`, `NodeConfiguration`, `Storage`, `ClientMode`,
`NodeCount` and job registrations. The first step that needs a node calls `await context.EnsureStartedAsync()`, which builds and starts
`NodeCount` hosts. `RestartAsync()` stops and rebuilds them with the same storage. The context is disposed after each scenario (`Support/Hooks.cs`).

**Waiting for the engine.** Never sleep. `context.WaitUntilIdleAsync()` calls `IJobScheduler.WaitUntilIdleAsync` on every node: the engine must
pick up due work immediately when called and return once no job is due or running. Time only moves through `context.Clock` (`FakeTimeProvider`):

- shared When steps never move the clock;
- `AdvanceToAsync`/`AdvanceAsync` step through due jobs and recurring occurrences (`IJobScheduler.GetNextOccurrencesAsync`) and wait for idle at each stop, as `docs/testing.md` recommends;
- `RunPendingAsync(max)` steps through scheduled jobs only (retries, delays): use it in Then steps that need the retries to have happened.

`AdvanceToAsync` reads its stops from storage: scheduled jobs, each recurring job's stored `NextDueAt`, a pending occurrence a crashed node
left (`PendingSince` + 1 minute) and `context.WakeUps`, instants a step adds for work the engine cannot see coming (the planned end of a run
that takes time: "each run of ... needs N minutes"). It never calls a preview, so a holiday provider is only asked by the engine.

**Runtime setup before the nodes start.** A Given that needs a running node (a recurring job added with `AddOrUpdateRecurringAsync`, a paused
queue, an engine hook) adds a `Func<Task>` to `context.AfterStart`: `EnsureStartedAsync` runs them once, in order, right after the nodes
start, so later Givens can still register jobs.

The engine must stay correct when the clock jumps (several timer periods elapse in one `SetUtcNow`).

**Jobs that wait on the scenario.** A behaviour that must stay running (a held job, a job "needing 60 more seconds") waits through
`run.BlockOn(task)`: a gate, or `Task.Delay(span, context.Clock, run.CancellationToken)`. `run.BlockUntilCancelled()` waits for the job's
token (cancellation, timeout, shutdown). While a run is blocked, `context.WaitUntilIdleAsync()` does not wait for it (the engine's internal
`WaitUntilIdleAsync(isBlocked)`); once its task completes (clock moved, token cancelled) it waits for the run to end again. Blocked runs are
released when the scenario ends. Then:

- `await context.Runs.WaitForRunAsync(r => r.JobId == id)` waits until a run has started;
- `context.UntilAsync(condition, because)` waits for something the engine does asynchronously after a direct clock move
  (`context.Clock.Advance`/`SetUtcNow`), for example a shutdown releasing a job. It never sleeps: it checks the condition again each time the
  default storage answers a call (`StorageProbe`) or a timer is armed or dropped on the clock, and a test double can wake it with
  `context.Clock.Pulse()`. 30 s of real time only bound a wait that would hang;
- `context.Clock` is a `TestClock` (`tests/Shared/TestClock.cs`, shared with `Cronlyn.Tests`): `await context.Clock.TimerAsync(t => ...)` waits
  until the code under test armed a timer (`Due`, `ArmedAt`, `Disposed`), the deterministic sign that it now waits on the fake clock, so the next
  clock move fires it.

No `Task.Delay`, `Thread.Sleep` or `SpinWait` on real time in a step: wait for an event (a run, a timer, a storage call, a token) instead.

**Engine internals for tests** (`node.Engine`, `InternalsVisibleTo`): `IsStopping` (graceful shutdown began), `WaitUntilIdleAsync(isBlocked, ct)`,
`IsWaitingForPoll` (the loop waits on its 1-second poll timer). `Steps/Core/NodePollingSteps.cs` moves the clock only once the loop armed that timer
(`context.Clock.TimerAsync`), to test the poll interval without `WaitUntilIdleAsync`.
A node only declares other nodes dead if its own previous heartbeat is at most `NodeTimeout / 2` old: to test dead nodes, advance the clock in
steps of at most 30 seconds. To simulate a crash (no graceful release), dispose the node's host without `StopAsync` and remove it from
`context.Nodes`: its engine stops heartbeating and its jobs stay `Running` until another node marks it dead.

**Recurring occurrences** (`OccurrenceRecorder` in `Steps/Core/RecurringJobSteps.cs`): a real enqueue filter, registered on every node with
`cronlyn.AddEnqueueFilter<T>()`, that records each occurrence key it sees in `RecurringState`. It runs after the claim and before the insert,
so it counts builds per occurrence across nodes; to simulate a node that dies between the claim and the insert, it throws
`OperationCanceledException` on the first node that sees `RecurringState.CrashOn` (any other exception is a veto, which stores the occurrence
as skipped), and the step disposes that node.

**Core test doubles** (`Steps/Core/CoreTestDoubles.cs`): `ParentTestJob` (returns an output, for chains), `ChildTestJob`, `CompensationTestJob`,
`CapturingLoggerProvider` (log lines with their scope properties), `UnreachableStorage.Wrap(storage)` (a storage whose `PingAsync` fails),
`NoPayloadTestJob` (an `IJob`, recorded like `TestJob`), `TestHolidayProvider` (`Steps/Core/CalendarSteps.cs`: answers from a list or throws,
counts the years asked).

**Multi-node.** Each node is a separate `IHost` with its own DI container and `Node.Name` (`node-1`, `node-2`, ...), sharing the clock, the
`TestJobRegistry` and the storage. With the default in-memory storage, all nodes share one `InMemoryJobStorage` instance (kept across restarts,
which stands in for a persistent database). With `context.Storage = c => c.UseEntityFrameworkCore<...>()` the nodes share the database.
Per-node roles and names: `context.NodeConfiguration.Add((i, c) => c.Node.Roles = ...)`.

**Results.** When steps that return something set `context.LastResult` (or `LastException` when failure is the expected outcome);
`context.ResultAs<T>()` rethrows an unexpected exception. Steps that create the job the scenario talks about set `context.LastJobId`.

**Doc samples.** "Keep code samples compilable" compiles every ```` ```csharp ```` block of `docs/*.md` on its own, with the generator and analyzers
(`Steps/Docs/DocSamples.cs`). Statements run inside a method whose fields stand for `builder`, `cronlyn`, `jobs`, `payload`...; the types the
pages assume are stubs in `Steps/Docs/DocSampleHarness.cs.txt` (a block that declares a type of the same name replaces the stub). A block that
cannot compile by nature opts out with `<!-- snippet: skip <reason> -->` on the line before its fence; never use it to hide an API mismatch.

**Secret redaction (FailureDiagnosis, AI and MCP).** `Given the execution logs contain a connection string with a password` (AI) writes a failed
`sync-invoices` job with that log line through the storage SPI, before the nodes start, and sets `LastJobId`. Each `When the logs are ...` step
(`sent to the model for a diagnosis`: AI; `returned by "get_execution_logs"`: MCP) puts the text that left Cronlyn in `context.LastResult`
(a string, or an object serialized to JSON). `Then the password is replaced by "[REDACTED]"` (AI) checks it.

**Run.** `dotnet test --project tests/Cronlyn.Specs -- --filter-class "*SchedulingFeature*"`; tags become `Category` traits (`v1`, `v2`, `ai`, `infra`).
