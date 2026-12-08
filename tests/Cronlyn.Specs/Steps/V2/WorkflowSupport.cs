using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using Cronlyn.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.V2;

/// <summary>One step of a <see cref="TestWorkflow"/>: <c>step</c> (runs the recorder), <c>approval</c> or <c>event</c>.</summary>
public sealed record TestWorkflowStep(string Kind, string Name, double? TimeoutHours = null, string? CorrelationId = null);

public sealed record TestWorkflowPlan(IReadOnlyList<TestWorkflowStep> Steps);

/// <summary>
/// The workflow behind every DurableWorkflows scenario: it interprets a plan. Each <c>step</c> receives the previous step's output (or the
/// approval decision, or the event payload) as JSON. An expired approval runs the <c>timeout-branch</c> step and ends.
/// </summary>
public sealed class TestWorkflow(WorkflowStepRecorder recorder) : IWorkflow<TestWorkflowPlan>
{
    public const string Name = "test-workflow";
    public const string TimeoutBranch = "timeout-branch";

    public Task RunAsync(TestWorkflowPlan plan, WorkflowContext workflow, CancellationToken cancellationToken)
        => RunPlanAsync(plan, recorder, workflow, cancellationToken);

    public static async Task RunPlanAsync(TestWorkflowPlan plan, WorkflowStepRecorder recorder, WorkflowContext workflow, CancellationToken cancellationToken)
    {
        string? previous = null;
        foreach (var step in plan.Steps)
        {
            switch (step.Kind)
            {
                case "approval":
                    var decision = await workflow.WaitForApprovalAsync(
                        step.Name, step.TimeoutHours is { } hours ? TimeSpan.FromHours(hours) : null, cancellationToken: cancellationToken);
                    if (decision.State == ApprovalState.Expired)
                    {
                        await workflow.StepAsync(TimeoutBranch, ct => recorder.RunAsync(TimeoutBranch, null, ct), cancellationToken);
                        return;
                    }

                    previous = JsonSerializer.Serialize(decision, WorkflowStepRecorder.Json);
                    break;
                case "event":
                    previous = (await workflow.WaitForEventAsync<JsonElement>(step.Name, step.CorrelationId!, cancellationToken)).GetRawText();
                    break;
                default:
                    var input = previous;
                    previous = await workflow.StepAsync(step.Name, ct => recorder.RunAsync(step.Name, input, ct), cancellationToken);
                    break;
            }
        }
    }
}

/// <summary>The code of each deployed version of the versioned test workflow, and which versions the next node start registers.</summary>
public sealed class TestWorkflowVersions
{
    public Dictionary<int, TestWorkflowPlan> Code { get; } = [];

    public HashSet<int> Deployed { get; } = [];
}

/// <summary>Version 1 and version 2 of one workflow, <see cref="TestWorkflow.Name"/>: two classes, as two versions of the code would be. The input is unused.</summary>
public sealed class TestWorkflowV1(WorkflowStepRecorder recorder, TestWorkflowVersions versions) : IWorkflow<string>
{
    public Task RunAsync(string input, WorkflowContext workflow, CancellationToken cancellationToken)
        => TestWorkflow.RunPlanAsync(versions.Code[1], recorder, workflow, cancellationToken);
}

public sealed class TestWorkflowV2(WorkflowStepRecorder recorder, TestWorkflowVersions versions) : IWorkflow<string>
{
    public Task RunAsync(string input, WorkflowContext workflow, CancellationToken cancellationToken)
        => TestWorkflow.RunPlanAsync(versions.Code[2], recorder, workflow, cancellationToken);
}

public sealed record WorkflowStepRun(string Name, string? Input, Exception? Exception);

/// <summary>Records every step run of <see cref="TestWorkflow"/>; a behaviour per step name can make it fail.</summary>
public sealed class WorkflowStepRecorder
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private readonly ConcurrentQueue<WorkflowStepRun> _runs = new();
    private readonly ConcurrentQueue<string> _started = new();

    /// <summary>Run before a step completes; receives how many times the step had started before (it may never finish).</summary>
    public ConcurrentDictionary<string, Func<int, Task>> Behaviours { get; } = new();

    /// <summary>The runs of a step that finished (succeeded or threw).</summary>
    public IReadOnlyList<WorkflowStepRun> Of(string name) => [.. _runs.Where(r => r.Name == name)];

    /// <summary>How many times a step started, finished or not.</summary>
    public int StartsOf(string name) => _started.Count(n => n == name);

    public async Task<string> RunAsync(string name, string? input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var previousStarts = StartsOf(name);
        _started.Enqueue(name);
        Exception? exception = null;
        try
        {
            if (Behaviours.TryGetValue(name, out var behaviour))
            {
                await behaviour(previousStarts);
            }
        }
        catch (Exception e)
        {
            exception = e;
        }

        _runs.Enqueue(new WorkflowStepRun(name, input, exception));
        return exception is null ? $"{name}-output" : throw exception;
    }
}

/// <summary>Scenario state of the V2 work package (one instance per scenario, injected by Reqnroll).</summary>
public sealed class V2Scenario(CronlynTestContext context)
{
    private bool _workflowRegistered;

    public WorkflowStepRecorder Recorder { get; } = new();

    public TestWorkflowPlan? Plan { get; set; }

    public string? WorkflowId { get; set; }

    public Guid? FanOutId { get; set; }

    public FanInPolicy FanInPolicy { get; set; } = FanInPolicy.AllMustSucceed;

    public FanOutRecorder FanOut { get; } = new();

    public WorkflowClient Workflows => context.FirstNode.Services.GetRequiredService<WorkflowClient>();

    /// <summary>What the dashboard's approval list and the approve/reject buttons use, built over the first node's services.</summary>
    public ApprovalService Approvals => ApprovalService.Create(context.FirstNode.Services);

    /// <summary>Registers <see cref="TestWorkflow"/> (3 attempts, 1 second apart) before the nodes start.</summary>
    public void RegisterWorkflow(TestWorkflowPlan plan)
    {
        Plan = plan;
        if (_workflowRegistered)
        {
            return;
        }

        _workflowRegistered = true;
        context.ServiceConfiguration.Add(services => services.AddSingleton(Recorder));
        context.CronlynConfiguration.Add(cronlyn => cronlyn.AddWorkflow<TestWorkflow, TestWorkflowPlan>(
            TestWorkflow.Name, job => job.Retry = RetryPolicy.Exponential(3, TimeSpan.FromSeconds(1))));
    }

    public async Task<string> StartWorkflowAsync()
    {
        await context.EnsureStartedAsync();
        WorkflowId = await Workflows.StartAsync<TestWorkflow>(Plan ?? throw new InvalidOperationException("No workflow plan."));
        await context.WaitUntilIdleAsync();
        return WorkflowId;
    }

    public async Task<WorkflowInstance> GetWorkflowAsync()
        => await Workflows.GetAsync(WorkflowId ?? throw new InvalidOperationException("No workflow was started."))
            ?? throw new InvalidOperationException($"Workflow {WorkflowId} is not stored.");

    public static ClaimsPrincipal User(string name, params string[] roles)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, name), .. roles.Select(r => new Claim(ClaimTypes.Role, r))], "Test"));
}

// Fan-out jobs

public sealed record CatalogBatch(int Index);

public sealed record BatchOutput(int Index, int Products);

public sealed class ProcessBatch(FanOutRecorder recorder) : IJob<CatalogBatch, BatchOutput>
{
    public async Task<BatchOutput> ExecuteAsync(CatalogBatch payload, JobContext context, CancellationToken cancellationToken)
    {
        recorder.Batches.Enqueue(payload.Index);
        if (payload.Index == recorder.GatedBatch)
        {
            recorder.Blocked.TryAdd(context.JobId, 0);
            recorder.Started.Release();
            await recorder.Gate.Task.WaitAsync(cancellationToken);
            recorder.Blocked.TryRemove(context.JobId, out _);
        }

        if (recorder.RunUntilCancelled)
        {
            recorder.Running.Release();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return payload.Index == recorder.FailingBatch || (context.Attempt == 1 && (payload.Index == recorder.FailOnceBatch || recorder.OnlySucceeding is { } only && payload.Index != only))
            ? throw new InvalidOperationException($"Batch {payload.Index} failed.")
            : new BatchOutput(payload.Index, 100 + payload.Index);
    }
}

public sealed class MergeResults(FanOutRecorder recorder) : IJob<BatchOutput?[]>
{
    public Task ExecuteAsync(BatchOutput?[] payload, JobContext context, CancellationToken cancellationToken)
    {
        recorder.Merges.Enqueue(payload);
        return Task.CompletedTask;
    }
}

public sealed class FanOutRecorder
{
    public int? FailingBatch { get; set; }

    /// <summary>This batch fails its first attempt only, then waits <see cref="RetryDelay"/> for its retry.</summary>
    public int? FailOnceBatch { get; set; }

    /// <summary>Every batch but this one fails its first attempt (null: none does).</summary>
    public int? OnlySucceeding { get; set; }

    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The batch jobs' time to live (null: they never expire).</summary>
    public TimeSpan? TimeToLive { get; set; }

    /// <summary>At most this many batch jobs run at once (null: no limit).</summary>
    public int? MaxRunning { get; set; }

    /// <summary>Each batch job signals <see cref="Running"/>, then runs until its cancellation token fires.</summary>
    public bool RunUntilCancelled { get; set; }

    public SemaphoreSlim Running { get; } = new(0);

    /// <summary>This batch job waits on <see cref="Gate"/> after it starts (null: none does).</summary>
    public int? GatedBatch { get; set; }

    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SemaphoreSlim Started { get; } = new(0);

    public ConcurrentDictionary<JobId, byte> Blocked { get; } = new();

    public ConcurrentQueue<int> Batches { get; } = new();

    public ConcurrentQueue<BatchOutput?[]> Merges { get; } = new();

    public ConcurrentQueue<FanOutCounts> Counts { get; } = new();
}
