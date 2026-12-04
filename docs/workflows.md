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

A workflow splits work into parallel jobs, for example a catalog into 10 batches. When all 10 succeed, the merge job runs once with the 10 outputs.

With the fan-in policy `AllMustSucceed`, if one batch job is dead-lettered, the merge job does not run and the workflow is `Failed`, with the failing branch identified.

## Durable workflows (v2, `Cronlyn.Workflows`)

Each step's result is persisted. Durable workflows are the base for long-running processes and AI agents.

- **Resume after a crash.** A workflow with steps `fetch`, `summarize` and `publish`, where the first two have completed, resumes at `publish` after a crash and restart. `summarize` is not executed again.
- **Wait for human approval.** A step such as `await-approval` puts the workflow in `WaitingForApproval`. It does not occupy a worker while it waits. The approval link is available from code, the dashboard and the MCP server.
- **Continue after approval.** When an authorized user approves, for example with the comment "OK to publish", the next step receives the decision and the comment. An approval from a user without the permission is refused, and the workflow keeps waiting.
- **Expire an unanswered approval.** When the step's timeout (for example 72 hours) runs out with no answer, the timeout branch runs and the workflow records `ApprovalExpired`.
- **Wait for an external event.** A step can wait for an event such as `payment-confirmed` with a correlation id (`order-981`). Publishing that event resumes the workflow with the event's payload.
