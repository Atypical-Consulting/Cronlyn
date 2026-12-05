using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cronlyn.Storage;

namespace Cronlyn.Workflows;

/// <summary>
/// A durable workflow. <see cref="RunAsync"/> is replayed from the start each time the workflow resumes: a completed step returns its stored
/// result instead of running again. Keep the code between steps deterministic, and do not catch exceptions around the waits.
/// </summary>
public interface IWorkflow<in TInput>
{
    /// <summary>The workflow's code: its steps and waits, run with <paramref name="input"/> and replayed from the start on each resume.</summary>
    Task RunAsync(TInput input, WorkflowContext workflow, CancellationToken cancellationToken);
}

/// <summary>Where a workflow run is.</summary>
public enum WorkflowState
{
    /// <summary>Started or resumed, running its steps.</summary>
    Running,
    /// <summary>Waiting at an approval step. No worker is occupied.</summary>
    WaitingForApproval,
    /// <summary>Waiting for an external event. No worker is occupied.</summary>
    WaitingForEvent,
    /// <summary>Ran to the end.</summary>
    Succeeded,
    /// <summary>
    /// Could not resume: the version it started with is no longer registered (<c>CRN-WORKFLOW-VERSION-MISSING</c>). Register that version again
    /// and replay the dead-lettered job to resume it.
    /// </summary>
    Failed,
}

/// <summary>The kind of an entry in a workflow's history.</summary>
public enum WorkflowEventKind
{
    /// <summary>The run was started.</summary>
    Started,
    /// <summary>A step ran and its result was stored.</summary>
    StepCompleted,
    /// <summary>An approval request was created and the run waits for it.</summary>
    ApprovalRequested,
    /// <summary>The approval request was approved.</summary>
    Approved,
    /// <summary>The approval request was rejected.</summary>
    Rejected,
    /// <summary>The approval step's timeout ran out with no answer.</summary>
    ApprovalExpired,
    /// <summary>The event the run waited for was published.</summary>
    EventReceived,
    /// <summary>The run ran to the end.</summary>
    Succeeded,
    /// <summary>The run could not resume; the entry's detail is the error code.</summary>
    Failed,
}

/// <summary>One entry of a workflow's history.</summary>
public sealed record WorkflowEvent(DateTimeOffset Timestamp, WorkflowEventKind Kind, string? Step = null, string? Detail = null);

/// <summary>A workflow run, as stored.</summary>
public sealed record WorkflowInstance
{
    /// <summary>The run's id, returned by <c>StartAsync</c>.</summary>
    public required string Id { get; init; }

    /// <summary>The workflow's registered name.</summary>
    public required string Name { get; init; }

    /// <summary>Where the run is.</summary>
    public required WorkflowState State { get; init; }

    /// <summary>The input, as JSON.</summary>
    public string? Input { get; init; }

    /// <summary>The version of the workflow's code the run started with, and resumes with (1 for a run stored before versions existed).</summary>
    public int Version { get; init; } = 1;

    /// <summary>When the run was started.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the run was last saved.</summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>The step the workflow waits at, while it waits.</summary>
    public string? WaitingFor { get; init; }

    /// <summary>The pending approval request, while the workflow waits for approval.</summary>
    public long? ApprovalRequestId { get; init; }

    /// <summary>What happened to the run, oldest first.</summary>
    public IReadOnlyList<WorkflowEvent> History { get; init; } = [];
}

/// <summary>The decision returned by <see cref="WorkflowContext.WaitForApprovalAsync"/>.</summary>
public sealed record ApprovalDecision(ApprovalState State, string? DecidedBy, string? Comment, DateTimeOffset? DecidedAt)
{
    /// <summary>Whether the request was approved; false when it was rejected or expired.</summary>
    public bool IsApproved => State == ApprovalState.Approved;
}

/// <summary>A workflow registered with <c>AddWorkflow</c>.</summary>
internal sealed record WorkflowDefinition(string Name, Type WorkflowType, Type InputType)
{
    /// <summary>The version of the workflow's code: a run records the version it started with and resumes only with that version. 1 by default.</summary>
    public int Version { get; init; } = 1;

    // Resolves the workflow and runs it with the stored input: built where the generic types are known, so no reflection.
    internal Func<IServiceProvider, string?, WorkflowContext, CancellationToken, Task>? Run { get; init; }
}

/// <summary>Durable steps and waits, passed to <see cref="IWorkflow{TInput}.RunAsync"/>.</summary>
public sealed class WorkflowContext
{
    private readonly WorkflowStore _store;
    private readonly ApprovalService _approvals;
    private readonly IJobScheduler _jobs;
    private readonly TimeProvider _clock;

    internal WorkflowContext(WorkflowStore store, WorkflowInstance instance, ApprovalService approvals, IJobScheduler jobs, TimeProvider clock)
    {
        _store = store;
        Instance = instance;
        _approvals = approvals;
        _jobs = jobs;
        _clock = clock;
    }

    /// <summary>The run's id.</summary>
    public string Id => Instance.Id;

    /// <summary>The workflow's registered name.</summary>
    public string Name => Instance.Name;

    internal WorkflowInstance Instance { get; private set; }

    /// <summary>Runs <paramref name="run"/> once and stores its result; on replay, returns the stored result without running it.</summary>
    [RequiresUnreferencedCode(CronlynWorkflowExtensions.ReflectionJson)]
    [RequiresDynamicCode(CronlynWorkflowExtensions.ReflectionJson)]
    public async Task<T> StepAsync<T>(string name, Func<CancellationToken, Task<T>> run, CancellationToken cancellationToken = default)
    {
        if (await _store.GetStepAsync(name, cancellationToken) is { } stored)
        {
            return JsonSerializer.Deserialize<T>(stored, WorkflowStore.Json)!;
        }

        var result = await run(cancellationToken);
        await CompleteStepAsync(name, JsonSerializer.Serialize(result, WorkflowStore.Json), new WorkflowEvent(_clock.GetUtcNow(), WorkflowEventKind.StepCompleted, name), cancellationToken);
        return result;
    }

    /// <summary>Runs <paramref name="run"/> once; on replay, skips it.</summary>
    [RequiresUnreferencedCode(CronlynWorkflowExtensions.ReflectionJson)]
    [RequiresDynamicCode(CronlynWorkflowExtensions.ReflectionJson)]
    public Task StepAsync(string name, Func<CancellationToken, Task> run, CancellationToken cancellationToken = default)
        => StepAsync(name, async ct =>
        {
            await run(ct);
            return true;
        }, cancellationToken);

    /// <summary>
    /// Waits for a human decision: creates an approval request (visible from code, the dashboard and the MCP server) and suspends the
    /// workflow in <see cref="WorkflowState.WaitingForApproval"/>, freeing the worker. Returns the decision once a user allowed to decide
    /// (<c>approvals:decide</c> and the <c>Authorize</c> rules, with the workflow as the job) approves or rejects, or an
    /// <see cref="ApprovalState.Expired"/> decision once <paramref name="timeout"/> runs out (the workflow records <see cref="WorkflowEventKind.ApprovalExpired"/>).
    /// </summary>
    public async Task<ApprovalDecision> WaitForApprovalAsync(string step, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (await _store.GetStepAsync(step, cancellationToken) is { } stored)
        {
            return JsonSerializer.Deserialize<ApprovalDecision>(stored, WorkflowStore.Json)!;
        }

        ApprovalRequest approval;
        if (await _store.GetValueAsync($"approval:{step}", cancellationToken) is { } approvalId)
        {
            approval = await _approvals.ExpireAsync(long.Parse(approvalId, System.Globalization.CultureInfo.InvariantCulture), cancellationToken);
        }
        else
        {
            // ponytail: a crash between these two writes creates a second request on replay; the first one stays pending until it expires.
            approval = await _approvals.RequestAsync(new NewApprovalRequest
            {
                Source = "workflow",
                RequestedBy = Name,
                Action = step,
                Target = Id,
                Timeout = timeout,
                ResumeJobName = Name,
                ResumePayload = WorkflowStore.ResumePayload(Id),
            }, cancellationToken);
            await _store.SetValueAsync($"approval:{step}", approval.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken);
            if (approval.ExpiresAt is { } expiresAt)
            {
                await _jobs.ScheduleAsync(Name, JsonElement.Parse(WorkflowStore.ResumePayload(Id)), expiresAt, cancellationToken: cancellationToken);
            }

            await SaveAsync(Instance with
            {
                History = [.. Instance.History, new WorkflowEvent(_clock.GetUtcNow(), WorkflowEventKind.ApprovalRequested, step, approval.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            }, cancellationToken);
        }

        if (approval.State == ApprovalState.Pending)
        {
            await SuspendAsync(WorkflowState.WaitingForApproval, step, approval.Id, cancellationToken);
        }

        var decision = new ApprovalDecision(approval.State, approval.DecidedBy, approval.Comment, approval.DecidedAt);
        var kind = approval.State switch
        {
            ApprovalState.Approved => WorkflowEventKind.Approved,
            ApprovalState.Rejected => WorkflowEventKind.Rejected,
            _ => WorkflowEventKind.ApprovalExpired,
        };
        await CompleteStepAsync(step, JsonSerializer.Serialize(decision, WorkflowStore.Json), new WorkflowEvent(_clock.GetUtcNow(), kind, step, approval.Comment), cancellationToken);
        return decision;
    }

    /// <summary>
    /// Waits for the event <paramref name="eventName"/> with <paramref name="correlationId"/>, published with
    /// <see cref="WorkflowClient.PublishEventAsync"/>, and returns its payload. The workflow is suspended in
    /// <see cref="WorkflowState.WaitingForEvent"/> meanwhile. An event published before the workflow reaches this step is kept and used.
    /// </summary>
    [RequiresUnreferencedCode(CronlynWorkflowExtensions.ReflectionJson)]
    [RequiresDynamicCode(CronlynWorkflowExtensions.ReflectionJson)]
    public async Task<TPayload> WaitForEventAsync<TPayload>(string eventName, string correlationId, CancellationToken cancellationToken = default)
    {
        var step = $"event:{eventName}:{correlationId}";
        if (await _store.GetStepAsync(step, cancellationToken) is not { } payload)
        {
            payload = await WorkflowStore.GetEventAsync(_store.Storage, eventName, correlationId, cancellationToken);
            if (payload is null)
            {
                await WorkflowStore.SetWaiterAsync(_store.Storage, eventName, correlationId, Id, cancellationToken);

                // Read again: the event may have been published between the first read and registering as a waiter.
                payload = await WorkflowStore.GetEventAsync(_store.Storage, eventName, correlationId, cancellationToken)
                    ?? await SuspendAsync<string>(WorkflowState.WaitingForEvent, step, null, cancellationToken);
            }

            await CompleteStepAsync(step, payload, new WorkflowEvent(_clock.GetUtcNow(), WorkflowEventKind.EventReceived, eventName, correlationId), cancellationToken);
        }

        return JsonSerializer.Deserialize<TPayload>(payload, WorkflowStore.Json)!;
    }

    private async Task CompleteStepAsync(string step, string resultJson, WorkflowEvent completed, CancellationToken cancellationToken)
    {
        await _store.SetStepAsync(step, resultJson, cancellationToken);
        await SaveAsync(Instance with
        {
            State = WorkflowState.Running,
            WaitingFor = null,
            ApprovalRequestId = null,
            History = [.. Instance.History, completed],
        }, cancellationToken);
    }

    private async Task<T> SuspendAsync<T>(WorkflowState state, string step, long? approvalId, CancellationToken cancellationToken)
    {
        await SuspendAsync(state, step, approvalId, cancellationToken);
        return default!;
    }

    private async Task SuspendAsync(WorkflowState state, string step, long? approvalId, CancellationToken cancellationToken)
    {
        await SaveAsync(Instance with { State = state, WaitingFor = step, ApprovalRequestId = approvalId }, cancellationToken);
        throw new WorkflowSuspendedException();
    }

    internal async Task SaveAsync(WorkflowInstance instance, CancellationToken cancellationToken)
    {
        Instance = instance with { UpdatedAt = _clock.GetUtcNow() };
        await _store.SaveInstanceAsync(Instance, cancellationToken);
    }
}

/// <summary>Ends the current execution while the workflow waits; the job completes and frees its worker.</summary>
internal sealed class WorkflowSuspendedException() : Exception("The workflow is waiting.");

/// <summary>The resume job's payload.</summary>
internal sealed record WorkflowRun(string WorkflowId);

[JsonSerializable(typeof(WorkflowRun))]
internal sealed partial class WorkflowJsonContext : JsonSerializerContext;

/// <summary>A workflow's state in the storage SPI's key-value store (scope <c>cronlyn:workflow:{id}</c>).</summary>
internal sealed class WorkflowStore(IJobStorage storage, string workflowId)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web) { Converters = { new JsonStringEnumConverter() } };

    private const string EventScope = "cronlyn:workflow-events";

    private readonly string _scope = $"cronlyn:workflow:{workflowId}";

    public IJobStorage Storage => storage;

    public static string ResumePayload(string workflowId) => JsonSerializer.Serialize(new WorkflowRun(workflowId), WorkflowJsonContext.Default.WorkflowRun);

    public async Task<WorkflowInstance?> GetInstanceAsync(CancellationToken cancellationToken)
        => await GetValueAsync("instance", cancellationToken) is { } json ? JsonSerializer.Deserialize<WorkflowInstance>(json, Json) : null;

    public Task SaveInstanceAsync(WorkflowInstance instance, CancellationToken cancellationToken)
        => SetValueAsync("instance", JsonSerializer.Serialize(instance, Json), cancellationToken);

    public Task<string?> GetStepAsync(string step, CancellationToken cancellationToken) => GetValueAsync($"step:{step}", cancellationToken);

    public Task SetStepAsync(string step, string resultJson, CancellationToken cancellationToken) => SetValueAsync($"step:{step}", resultJson, cancellationToken);

    public Task<string?> GetValueAsync(string key, CancellationToken cancellationToken) => storage.GetValueAsync(_scope, key, cancellationToken);

    public Task SetValueAsync(string key, string value, CancellationToken cancellationToken) => storage.SetValueAsync(_scope, key, value, null, cancellationToken);

    /// <summary>
    /// Sets every value of a finished run to expire at <paramref name="finishedAt"/>: its instance, step results, approval ids and the event
    /// waiters it still holds. The retention cleanup deletes them with the executions that finished then.
    /// </summary>
    public async Task ExpireAsync(WorkflowInstance instance, DateTimeOffset finishedAt, CancellationToken cancellationToken)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { "instance" };
        foreach (var e in instance.History)
        {
            switch (e.Kind)
            {
                case WorkflowEventKind.StepCompleted or WorkflowEventKind.Approved or WorkflowEventKind.Rejected or WorkflowEventKind.ApprovalExpired:
                    keys.Add($"step:{e.Step}");
                    break;
                case WorkflowEventKind.ApprovalRequested:
                    keys.Add($"approval:{e.Step}");
                    break;
                case WorkflowEventKind.EventReceived:
                    keys.Add($"step:event:{e.Step}:{e.Detail}");
                    var waiter = $"waiter:{e.Step}:{e.Detail}";
                    if (await storage.GetValueAsync(EventScope, waiter, cancellationToken) == workflowId) // not one another run registered since
                    {
                        await storage.SetValueAsync(EventScope, waiter, workflowId, finishedAt, cancellationToken);
                    }

                    break;
            }
        }

        foreach (var key in keys)
        {
            if (await GetValueAsync(key, cancellationToken) is { } value)
            {
                await storage.SetValueAsync(_scope, key, value, finishedAt, cancellationToken);
            }
        }
    }

    public static Task<string?> GetEventAsync(IJobStorage storage, string name, string correlationId, CancellationToken cancellationToken)
        => storage.GetValueAsync(EventScope, $"event:{name}:{correlationId}", cancellationToken);

    public static Task SetEventAsync(IJobStorage storage, string name, string correlationId, string payload, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        => storage.SetValueAsync(EventScope, $"event:{name}:{correlationId}", payload, expiresAt, cancellationToken);

    // ponytail: one waiter per event name and correlation id (the last one registered); a list would need an SPI append.
    public static Task<string?> GetWaiterAsync(IJobStorage storage, string name, string correlationId, CancellationToken cancellationToken)
        => storage.GetValueAsync(EventScope, $"waiter:{name}:{correlationId}", cancellationToken);

    public static Task SetWaiterAsync(IJobStorage storage, string name, string correlationId, string workflowId, CancellationToken cancellationToken)
        => storage.SetValueAsync(EventScope, $"waiter:{name}:{correlationId}", workflowId, null, cancellationToken);
}
