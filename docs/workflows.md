# Chaining and workflows

Chaining runs jobs one after another (v1). Durable workflows go further: a workflow is a series of persisted steps that resumes after a crash without redoing finished steps, and can wait days for a human (v2).

## Continuations

```csharp
await jobs.Chain()
    .Then<ImportCatalog>(new ImportCatalogPayload("eu"))
    .Then<RebuildSearchIndex>()
    .EnqueueAsync();
```

When `import-catalog` succeeds, `rebuild-search-index` is enqueued with the parent's output as its input. The parent implements `IJob<TPayload, TResult>`, and the child takes `TResult` as its payload. The build checks that the types match.

## Compensation

```csharp
await jobs.Chain()
    .Then<ReserveStock>(order)
    .Then<ChargeCard>()
    .CompensateWith<ReleaseStock>()
    .EnqueueAsync();
```

When `charge-card` is dead-lettered, `release-stock` is enqueued.

## Fan-out and fan-in (v2)

A fan-out splits work into parallel jobs, for example a catalog into 10 batches. When all 10 succeed, the merge job runs once with the 10 outputs, in the order of the payloads. Fan-out ships in `Cronlyn`; turn it on once:

```csharp
cronlyn.AddFanOut();
```

It is opt-in because it adds a middleware that reads each finished job from storage to see whether it belongs to a fan-out. After each branch execution, an internal job, `cronlyn-fan-in`, checks the branches and enqueues the merge job when the fan-in condition is met.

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
| `AllMustSucceed` (default) | Runs once every branch has succeeded. If one branch is dead-lettered, it never runs and the fan-out is `Failed`, with the failing branch in `FailedBranches`. |
| `AllComplete` | Runs once every branch has finished; a branch that did not succeed gives `null` in its place. |

`FanOutStatus` has the fan-out's `State` (`Running`, `Succeeded` once the merge job is enqueued, `Failed`), its `Branches` (job ids, in the order of the payloads), its `FailedBranches` and its `MergeJobId`. Each branch is an ordinary job: it follows its own retry policy, and a dead-lettered branch can be replayed from the dashboard. The merge job is enqueued at most once, even when several branches finish at the same time.

## Durable workflows (v2, `Cronlyn.Workflows`)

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

A workflow runs as a job of its name. `AddWorkflow` takes the same options as a job (`job => job.Retry = ...`), and never runs two executions of the same workflow run at once. `WorkflowInstance` has the run's `State` (`Running`, `WaitingForApproval`, `WaitingForEvent`, `Succeeded`), the step it waits at, its pending `ApprovalRequestId`, and its `History`: `Started`, `StepCompleted`, `ApprovalRequested`, `Approved`, `Rejected`, `ApprovalExpired`, `EventReceived`, `Succeeded`.

### Resume after a crash

`RunAsync` is replayed from the start each time the workflow resumes: a step that has completed returns its stored result and does not run again. A workflow with steps `fetch`, `summarize` and `publish`, where the first two have completed, resumes at `publish` after a crash and restart. `summarize` is not executed again.

Because of the replay, keep the code between steps deterministic (no `DateTime.Now`, no random numbers outside a step), give each step a unique name, and do not catch exceptions around `WaitForApprovalAsync` and `WaitForEventAsync`: they end the current execution while the workflow waits. A step that keeps failing dead-letters the workflow's job; replaying it resumes the workflow at that step.

### Wait for human approval

`WaitForApprovalAsync` creates an approval request and puts the workflow in `WaitingForApproval`. The execution ends, so it does not occupy a worker while it waits. The request is available:

- from code: `run.ApprovalRequestId`, and `ApprovalService` (`GetAsync`, `ListAsync`, `QueryAsync` for a state and a page, `ApproveAsync`, `RejectAsync`);
- from the dashboard: its approval list, at `<dashboard path>/approvals/<id>` (`ApprovalRequest.Link`);
- from the MCP server: the `list_approvals` tool.

```csharp
WorkflowInstance? run = await workflows.GetAsync(workflowId);
ApprovalRequest request = await approvals.ApproveAsync(run!.ApprovalRequestId!.Value, user, comment: "OK to publish");
```

When an authorized user approves, for example with the comment "OK to publish", the workflow resumes and the next step receives the decision and the comment (`ApprovalDecision`: `State`, `DecidedBy`, `Comment`, `DecidedAt`). Only a user with the permission `approvals:decide` can decide (without `cronlyn.Security`, a user in the role `CronlynApprover`); see [Security](security.md). To let only some users decide for one workflow, add a rule: the job it sees is the workflow, for example `s.Authorize((user, action, job) => action is not (CronlynAction.Approve or CronlynAction.Reject) || job.Name != "publish-article" || user.IsInRole("editors"))`. An approval from anyone else is refused with code `CRN-APPROVAL-FORBIDDEN`, and the workflow keeps waiting. Every approval, rejection and refusal is recorded in the audit log.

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

Workflows need nothing more from the storage provider: the run, its step results, its approval requests and published events live in the provider's key-value store, so every provider supports them.
