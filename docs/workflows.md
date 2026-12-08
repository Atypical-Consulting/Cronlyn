# Chaining and workflows

Chaining runs jobs one after another. Durable workflows go further: a workflow is a series of persisted steps that resumes after a crash without redoing finished steps, and can wait days for a human.

## Continuations

```csharp
await jobs.Chain()
    .Then<ImportCatalog>(new ImportCatalogPayload("eu"))
    .Then<RebuildSearchIndex>()
    .EnqueueAsync();
```

When `import-catalog` succeeds, `rebuild-search-index` is enqueued with the parent's output as its input. The parent implements `IJob<TPayload, TResult>`, and the child takes `TResult` as its payload. The build checks that the types match.

A chain is declared whole, before its first job is stored: there is no call that adds a continuation to a job that already exists. To follow a job enqueued earlier, enqueue the follow-up from the first job, or from an [`IJobEventHandler`](execution.md#job-events) on `Succeeded`.

## Compensation

```csharp
await jobs.Chain()
    .Then<ReserveStock>(order)
    .Then<ChargeCard>()
    .CompensateWith<ReleaseStock>()
    .EnqueueAsync();
```

When `charge-card` is dead-lettered, `release-stock` is enqueued.

## Fan-out and fan-in

A fan-out splits work into parallel jobs, for example a catalog into 10 batches. When all 10 succeed, the merge job runs once with the 10 outputs, in the order of the payloads. Fan-out ships in `Cronlyn`; turn it on once:

```csharp
cronlyn.AddFanOut();
```

It is opt-in because it adds a middleware that reads each finished job from storage to see whether it belongs to a fan-out. After a branch execution, an internal job, `cronlyn-fan-in`, checks the fan-out at the start of the second after next (one to two seconds later, so that the engine has stored the outcome of the executions that end last) and enqueues the merge job when the fan-in condition is met. Branches that finish in the same second share one check (key `cronlyn-fan-out:<id>:check:<second>`). It also checks once a minute while the fan-out runs, because a branch can end without an execution of its own: cancelled, expired or deleted while it waits, or dead-lettered before it starts because its payload has no migration path. Such a branch settles the fan-out within a minute.

Each branch is an `IJob<TPayload, TResult>`; the merge job takes an array of `TResult`:

```csharp
[CronlynJob("process-batch")]
public sealed class ProcessBatch : IJob<CatalogBatch, BatchResult>
{
    public Task<BatchResult> ExecuteAsync(CatalogBatch batch, JobContext context, CancellationToken cancellationToken)
        => Task.FromResult(new BatchResult(batch.Number, Products: 250));
}

[CronlynJob("merge-results")]
public sealed class MergeResults : IJob<BatchResult[]>
{
    public Task ExecuteAsync(BatchResult[] results, JobContext context, CancellationToken cancellationToken)
        => Task.CompletedTask;
}
```

Start it from `FanOutScheduler`, a scoped service:

```csharp
var batches = Enumerable.Range(1, 10).Select(n => new CatalogBatch(n));
Guid fanOutId = await fanOut.FanOut<ProcessBatch>(batches)
    .FanIn<MergeResults>(FanInPolicy.AllMustSucceed)
    .EnqueueAsync();

FanOutStatus? status = await fanOut.GetAsync(fanOutId);
```

The fan-in policy decides when the merge job runs:

| Policy | Merge job |
| --- | --- |
| `AllMustSucceed` (default) | Runs once every branch has succeeded. If one branch does not succeed (dead-lettered, cancelled, expired or deleted), it never runs and the fan-out is `Failed`, with that branch in `FailedBranches`. |
| `AllComplete` | Runs once every branch has finished; a branch that did not succeed gives `null` in its place. |

`FanOutStatus` has the fan-out's `State` (`Running`, `Succeeded` once the merge job is enqueued, `Failed`, `Cancelled`), its `Branches` (job ids, in the order of the payloads), its `FailedBranches`, its `MergeJobId`, and `BranchCount`, `SucceededCount` and `FailedCount`. While the fan-out runs, the counts are read when you ask: a waiting or running branch is in neither, a deleted one counts as failed. Each branch is an ordinary job: it follows its own retry policy, and a dead-lettered branch can be replayed from the dashboard. The merge job is enqueued at most once, even when several branches finish at the same time.

`EnqueueAsync` stores the branches in one atomic batch: either all 10 are stored or none is, so a storage failure half-way never leaves 6 branches running for a fan-out that will never merge. When the storage refuses the batch, for example because a job with the same id already exists, `EnqueueAsync` throws `InvalidOperationException`, no branch is stored and there is no fan-out to cancel. Every provider stores a batch atomically: in-memory under its lock, EF Core in one transaction (inside yours behind a savepoint, so a refused batch leaves the rest of your transaction usable), Redis in one Lua script.

### Branch keys and tags

By default a branch has the key `cronlyn-fan-out:<id>:<index>` and no tags of its own (only the reserved membership tag). Pass a selector to give each branch its own [idempotency key](execution.md#idempotency-keys) and [tags](jobs.md#tags), for work whose result depends only on its payload:

```csharp
await fanOut.FanOut<ProcessBatch>(Enumerable.Range(1, 10).Select(n => new CatalogBatch(n)), (batch, index) => new FanOutBranchOptions
    {
        IdempotencyKey = $"batch-{((CatalogBatch)batch).Number}",
        Tags = new Dictionary<string, string> { ["batch"] = ((CatalogBatch)batch).Number.ToString() },
    })
    .FanIn<MergeResults>()
    .EnqueueAsync();
```

- A branch whose key names an existing job (within `IdempotencyWindow`, 24 hours by default) reuses that job instead of running again. A succeeded job gives its output, a dead-lettered or cancelled one settles as a failed branch, and a waiting or running one is waited for. When every branch is already final, the merge job is enqueued at once.
- Membership no longer depends on the key. A new branch carries the reserved tag `cronlyn.fan-out` (the fan-out id), and a reused job's membership is recorded with the fan-out's state, so a custom key never breaks the fan-in.
- The selector may return null for a branch: it keeps the default key and no tags.
- The whole fan-out is refused with `CRN-INVALID-REQUEST`, and nothing is stored, when two branches have the same key (`branches[2]: the idempotency key same is already used by branches[1]`), a key is empty or starts with `cronlyn-` (reserved), or a tag breaks the tag rules or looks like a secret.

### Large fan-outs

A fan-out of tens of thousands of short branches, for example 300 repositories times 200 rules, costs a bounded amount of work per branch:

- Branches that finish in the same second share one fan-in check: 10,000 branches that succeed within a second enqueue one check, not 10,000.
- A check never reads the branches. It counts them by the reserved tag `cronlyn.fan-out` and their state, two indexed counts on every provider (EF Core's `job_tags` index, Redis's tag and state sets), and reads the fan-out's own state. The branch rows are read once, when the fan-out settles, and only if the merge job takes the outputs or a branch failed.
- The merge job can take counts instead of outputs, so its payload stays under 200 bytes whatever the number of branches.

Pass `FanInOutputs.Counts` to give the merge job a `FanOutCounts` (`FanOutId`, `Succeeded`, `Failed`) instead of the array of outputs. `FanInOutputs.Results`, the default, keeps the array. The merge job then reads the outputs it needs page by page:

```csharp
Guid fanOutId = await fanOut.FanOut<ProcessBatch>(Enumerable.Range(1, 10_000).Select(n => new CatalogBatch(n)))
    .FanIn<CountResults>(FanInPolicy.AllComplete, FanInOutputs.Counts)
    .EnqueueAsync();

[CronlynJob("count-results")]
public sealed class CountResults(FanOutScheduler fanOut) : IJob<FanOutCounts>
{
    public async Task ExecuteAsync(FanOutCounts counts, JobContext context, CancellationToken cancellationToken)
    {
        string? cursor = null;
        do
        {
            Page<FanOutBranch> page = await fanOut.GetBranchesAsync(counts.FanOutId, cursor, 1000, cancellationToken);
            foreach (FanOutBranch branch in page.Items)
            {
                // branch.JobId, branch.State (null once deleted), branch.Result (the output as JSON)
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
    }
}
```

`GetBranchesAsync` returns the branches in the order of the payloads, at most 1,000 per page (`limit` from 1 to 1,000, 1,000 by default; another limit throws `ArgumentOutOfRangeException`), each with its job id, its state and its result. It reads only the branches of the page. A fan-out of 10 branches into a merge job that takes the outputs still gets its 10 outputs.

Cancel a whole fan-out with its id:

```csharp
Guid fanOutId = await fanOut.FanOut<ProcessBatch>(Enumerable.Range(1, 10).Select(n => new CatalogBatch(n)))
    .FanIn<MergeResults>()
    .EnqueueAsync();

bool cancelled = await fanOut.CancelAsync(fanOutId);
```

The fan-out becomes `Cancelled` and its merge job never runs. Each branch is then cancelled as `IJobScheduler.CancelAsync` cancels one job: a branch that is still waiting is `Cancelled` at once and never runs; a running branch is asked to stop through its `CancellationToken` and ends `Cancelled` when it honours it. The waiting branches are cancelled before the running ones are asked to stop, so a worker freed by a stopping branch never starts a waiting one. With 3 branches running and 7 waiting, the 7 are cancelled without running and the 3 stop. Every cancellation is recorded in the audit log. `CancelAsync` returns false, and changes nothing, when the fan-out does not exist or is no longer `Running`.

## Durable workflows (`Cronlyn.Workflows`)

```bash
dotnet add package Cronlyn.Workflows
```

A workflow is a class with a `RunAsync` method. Each step's result is persisted. Durable workflows are the base for long-running processes and AI agents.

```csharp
using Cronlyn.Workflows;

public sealed class PublishArticle(IArticles articles) : IWorkflow<ArticleRequest>
{
    public async Task RunAsync(ArticleRequest input, WorkflowContext workflow, CancellationToken cancellationToken)
    {
        var text = await workflow.StepAsync("fetch", ct => articles.FetchAsync(input.Url, ct), cancellationToken);
        var summary = await workflow.StepAsync("summarize", ct => articles.SummarizeAsync(text, ct), cancellationToken);

        var decision = await workflow.WaitForApprovalAsync("await-approval", timeout: TimeSpan.FromHours(72), cancellationToken: cancellationToken);
        if (!decision.IsApproved)
        {
            // Rejected, or ApprovalExpired after 72 hours with no answer: the timeout branch.
            await workflow.StepAsync("notify-author", ct => articles.NotifyAuthorAsync(input.Url, decision.State, ct), cancellationToken);
            return;
        }

        await workflow.StepAsync("publish", ct => articles.PublishAsync(summary, decision.Comment, ct), cancellationToken);
    }
}
```

Register it under a name, then start runs with `WorkflowClient`, a scoped service:

```csharp
cronlyn.AddWorkflow<PublishArticle, ArticleRequest>("publish-article");
```

```csharp
string workflowId = await workflows.StartAsync<PublishArticle>(new ArticleRequest("https://example.com/post"));
WorkflowInstance? run = await workflows.GetAsync(workflowId);
```

A workflow runs as a job of its name. `AddWorkflow` takes the same options as a job (`job => job.Retry = ...`), and never runs two executions of the same workflow run at once. `WorkflowInstance` has the run's `State` (`Running`, `WaitingForApproval`, `WaitingForEvent`, `Succeeded`, `Failed`), the `Version` it started with, the step it waits at, its pending `ApprovalRequestId`, and its `History`: `Started`, `StepCompleted`, `ApprovalRequested`, `Approved`, `Rejected`, `ApprovalExpired`, `EventReceived`, `Succeeded`, `Failed`.

Step results, event payloads and the workflow's input go through reflection-based JSON: `AddWorkflow`, `StepAsync`, `WaitForEventAsync<TPayload>`, `StartAsync<TWorkflow>` and `PublishEventAsync` carry `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]`, so a trimmed or NativeAOT app gets a warning where it calls them. Workflows are not for NativeAOT apps yet; the core package and its jobs are.

### Resume after a crash

`RunAsync` is replayed from the start each time the workflow resumes: a step that has completed returns its stored result and does not run again. A workflow with steps `fetch`, `summarize` and `publish`, where the first two have completed, resumes at `publish` after a crash and restart. `summarize` is not executed again.

Because of the replay, keep the code between steps deterministic (no `DateTime.Now`, no random numbers outside a step), give each step a unique name, and do not catch exceptions around `WaitForApprovalAsync` and `WaitForEventAsync`: they end the current execution while the workflow waits. A step that keeps failing dead-letters the workflow's job; replaying it resumes the workflow at that step.

### Change a workflow's code: versions

A run can wait for days, and is replayed from the start each time it resumes: if you change the steps of a workflow while runs are in flight, a replay would meet steps that did not exist when the run started. So every run records the version of the workflow it started with, and resumes only with the code of that version.

Give the new code a new class and a new version number, and keep the old version registered next to it until its runs finish:

```csharp
cronlyn.AddWorkflow<PublishArticle, ArticleRequest>("publish-article");                // version 1
cronlyn.AddWorkflow<PublishArticleV2, ArticleRequest>("publish-article", version: 2);
```

```csharp
string workflowId = await workflows.StartAsync<PublishArticleV2>(new ArticleRequest("https://example.com/post"));
```

`StartAsync` starts a run on the version of the class you pass, and `WorkflowInstance.Version` records it. A run started on version 1 and waiting for approval when version 2 is deployed resumes on version 1 when it is approved: the steps that only version 2 has never run for it. `AddWorkflow` without a version registers version 1, so the runs started before you used versions are version 1 runs.

When a run resumes and its version is no longer registered, it fails with code `CRN-WORKFLOW-VERSION-MISSING`: its job is dead-lettered at once, without retries, the run's state is `Failed` and its history records `Failed`. Nothing of the new version runs for it. To finish it, register its version again and replay the job from the dashboard or with `RetryAsync`: the run resumes where it stopped. Find the runs of a version still in flight before you remove it.

The versions of a name share one job: its options (retry policy, queue, timeout) come from the first `AddWorkflow` call for that name. Registering the same name and version twice throws at startup.

### Wait for human approval

`WaitForApprovalAsync` creates an approval request and puts the workflow in `WaitingForApproval`. The execution ends, so it does not occupy a worker while it waits. The request is available:

- from code: `run.ApprovalRequestId`, and `ApprovalService` (`GetAsync`, `QueryAsync(state, cursor, limit)` for a page, `ApproveAsync`, `RejectAsync`);
- from the dashboard: its approval list, and each request's page at `<dashboard path>/approvals/<id>`;
- from the MCP server: the `list_approvals` tool.

```csharp
WorkflowInstance? run = await workflows.GetAsync(workflowId);
ApprovalRequest request = await approvals.ApproveAsync(run!.ApprovalRequestId!.Value, user, comment: "OK to publish");
```

When an authorized user approves, for example with the comment "OK to publish", the workflow resumes and the next step receives the decision and the comment (`ApprovalDecision`: `State`, `DecidedBy`, `Comment`, `DecidedAt`). Only a user with the permission `approvals:decide` can decide (without `cronlyn.AddSecurity`, a user in the role `CronlynApprover`); see [Security](security.md). To let only some users decide for one workflow, add a rule: the job it sees is the workflow, for example `s.Authorize((user, action, job) => action is not (CronlynAction.Approve or CronlynAction.Reject) || job.Name != "publish-article" || user.IsInRole("editors"))`. An approval from anyone else is refused with code `CRN-APPROVAL-FORBIDDEN`, and the workflow keeps waiting. Every approval, rejection and refusal is recorded in the audit log.

A rejection (`approvals.RejectAsync(id, user, comment: "Not this week")`, or **Reject** in the dashboard) also resumes the workflow: `WaitForApprovalAsync` returns a decision with `State` `Rejected` and `IsApproved` false, the next step decides what to do with it, and the workflow's history records `Rejected` with the comment.

### Expire an unanswered approval

When the step's timeout (for example 72 hours) runs out with no answer, the workflow resumes with an `Expired` decision: the timeout branch runs and the workflow records `ApprovalExpired`. Without a timeout, the request never expires.

### Wait for an external event

A step can wait for an event such as `payment-confirmed` with a correlation id (`order-981`). Publishing that event resumes the workflow with the event's payload.

```csharp
public sealed record PaymentConfirmed(int OrderId, decimal Amount);

public sealed class FulfillOrder : IWorkflow<Order>
{
    public async Task RunAsync(Order input, WorkflowContext workflow, CancellationToken cancellationToken)
    {
        PaymentConfirmed payment = await workflow.WaitForEventAsync<PaymentConfirmed>("payment-confirmed", $"order-{input.Id}", cancellationToken);
        // ship the order...
    }
}

// From a webhook, another job, anywhere in the app:
await workflows.PublishEventAsync("payment-confirmed", "order-981", new PaymentConfirmed(981, 42.50m));
```

The workflow waits in `WaitingForEvent` without occupying a worker. An event published before the workflow reaches the step is kept for the finished-execution retention (30 days by default) and used when it gets there.

### Storage

Workflows need nothing more from the storage provider: the run, its step results, its approval requests and published events live in the provider's key-value store, so every provider supports them. A run that succeeded is deleted with the finished executions, after the [retention](storage-and-clustering.md#retention) period; a failed one is kept until it is replayed.
