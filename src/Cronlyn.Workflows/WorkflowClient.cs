using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Cronlyn.Storage;
using Cronlyn.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn.Workflows
{
    /// <summary>Starts workflows, reads their state and publishes external events. Registered as a scoped service by <c>AddWorkflow</c>.</summary>
    public sealed class WorkflowClient
    {
        private readonly IJobStorage _storage;
        private readonly IJobScheduler _jobs;
        private readonly IEnumerable<WorkflowDefinition> _workflows;
        private readonly TimeProvider _clock;
        private readonly CronlynBuilder _options;

        internal WorkflowClient(IJobStorage storage, IJobScheduler jobs, IEnumerable<WorkflowDefinition> workflows, TimeProvider clock, CronlynBuilder options)
            => (_storage, _jobs, _workflows, _clock, _options) = (storage, jobs, workflows, clock, options);

        /// <summary>Starts a run of <typeparamref name="TWorkflow"/> with <paramref name="input"/> and returns its id. Its first step runs as soon as a worker is free.</summary>
        [RequiresUnreferencedCode(CronlynWorkflowExtensions.ReflectionJson)]
        [RequiresDynamicCode(CronlynWorkflowExtensions.ReflectionJson)]
        public async Task<string> StartAsync<TWorkflow>(object input, CancellationToken cancellationToken = default)
            where TWorkflow : class
        {
            var definition = _workflows.FirstOrDefault(w => w.WorkflowType == typeof(TWorkflow))
                ?? throw new InvalidOperationException($"{typeof(TWorkflow).Name} is not registered. Call cronlyn.AddWorkflow<{typeof(TWorkflow).Name}, TInput>(\"name\").");
            if (!definition.InputType.IsInstanceOfType(input))
            {
                throw new ArgumentException($"Workflow '{definition.Name}' expects an input of type {definition.InputType.Name}.", nameof(input));
            }

            var now = _clock.GetUtcNow();
            var instance = new WorkflowInstance
            {
                Id = Guid.CreateVersion7(now).ToString("N"),
                Name = definition.Name,
                State = WorkflowState.Running,
                Input = JsonSerializer.Serialize(input, definition.InputType, WorkflowStore.Json),
                Version = definition.Version,
                CreatedAt = now,
                UpdatedAt = now,
                History = [new WorkflowEvent(now, WorkflowEventKind.Started)],
            };
            await new WorkflowStore(_storage, instance.Id).SaveInstanceAsync(instance, cancellationToken);
            await ResumeAsync(definition.Name, instance.Id, cancellationToken);
            return instance.Id;
        }

        /// <summary>The workflow run with this id, or <see langword="null"/> when there is none.</summary>
        public Task<WorkflowInstance?> GetAsync(string workflowId, CancellationToken cancellationToken = default)
            => new WorkflowStore(_storage, workflowId).GetInstanceAsync(cancellationToken);

        /// <summary>
        /// Publishes an event: the workflow waiting for <paramref name="eventName"/> with <paramref name="correlationId"/> resumes with
        /// <paramref name="payload"/>. A workflow that reaches the wait later receives it too, within the finished-execution retention (30 days by default).
        /// </summary>
        [RequiresUnreferencedCode(CronlynWorkflowExtensions.ReflectionJson)]
        [RequiresDynamicCode(CronlynWorkflowExtensions.ReflectionJson)]
        public async Task PublishEventAsync(string eventName, string correlationId, object? payload = null, CancellationToken cancellationToken = default)
        {
            var json = JsonSerializer.Serialize(payload, payload?.GetType() ?? typeof(object), WorkflowStore.Json);
            await WorkflowStore.SetEventAsync(_storage, eventName, correlationId, json, _clock.GetUtcNow() + _options.Retention, cancellationToken);
            if (await WorkflowStore.GetWaiterAsync(_storage, eventName, correlationId, cancellationToken) is { } workflowId
                && await GetAsync(workflowId, cancellationToken) is { } instance)
            {
                await ResumeAsync(instance.Name, workflowId, cancellationToken);
            }
        }

        private Task<JobId> ResumeAsync(string name, string workflowId, CancellationToken cancellationToken)
            => _jobs.EnqueueAsync(name, JsonElement.Parse(WorkflowStore.ResumePayload(workflowId)), cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Runs (or replays) a workflow run with the code of the version it started with. Each resume is one execution of this job; a wait ends the
    /// execution successfully. One job per workflow name, whatever the number of versions registered under it.
    /// </summary>
    internal sealed class WorkflowJob(
        IServiceProvider services, IEnumerable<WorkflowDefinition> workflows, IJobStorage storage, IJobScheduler jobs, ApprovalService approvals, TimeProvider clock)
        : IJob<WorkflowRun>
    {
        public async Task ExecuteAsync(WorkflowRun run, JobContext context, CancellationToken cancellationToken)
        {
            var store = new WorkflowStore(storage, run.WorkflowId);
            var instance = await store.GetInstanceAsync(cancellationToken)
                ?? throw new InvalidOperationException($"No workflow with id '{run.WorkflowId}'.");
            if (instance.State == WorkflowState.Succeeded)
            {
                return; // a stale resume, such as the timeout of an approval that was answered
            }

            var workflowContext = new WorkflowContext(store, instance, approvals, jobs, clock);
            var definition = workflows.FirstOrDefault(w => w.Name == instance.Name && w.Version == instance.Version);
            if (definition?.Run is null)
            {
                var registered = string.Join(", ", workflows.Where(w => w.Name == instance.Name).Select(w => w.Version).Order());
                await workflowContext.SaveAsync(instance with
                {
                    State = WorkflowState.Failed,
                    History = [.. instance.History, new WorkflowEvent(clock.GetUtcNow(), WorkflowEventKind.Failed, Detail: CronlynErrorCodes.WorkflowVersionMissing)],
                }, cancellationToken);
                throw new CronlynException(
                    CronlynErrorCodes.WorkflowVersionMissing,
                    $"Workflow run '{instance.Id}' started on version {instance.Version} of '{instance.Name}', which is not registered (registered: {registered}).",
                    $"Register version {instance.Version} again next to the new one (cronlyn.AddWorkflow<TWorkflow, TInput>(\"{instance.Name}\", {instance.Version})) until its runs finish, then replay this job.");
            }

            try
            {
                await definition.Run(services, instance.Input, workflowContext, cancellationToken);
            }
            catch (WorkflowSuspendedException)
            {
                return;
            }

            var done = workflowContext.Instance;
            await workflowContext.SaveAsync(done with
            {
                State = WorkflowState.Succeeded,
                WaitingFor = null,
                History = [.. done.History, new WorkflowEvent(clock.GetUtcNow(), WorkflowEventKind.Succeeded)],
            }, cancellationToken);

            // A succeeded run is kept as long as a finished execution; a failed one stays, like its dead-lettered job, until it is replayed.
            await store.ExpireAsync(workflowContext.Instance, workflowContext.Instance.UpdatedAt, cancellationToken);
        }
    }
}

namespace Cronlyn
{
    /// <summary>Registers durable workflows (<c>AddWorkflow</c>).</summary>
    public static class CronlynWorkflowExtensions
    {
        internal const string ReflectionJson = "Workflows store inputs, step results and event payloads with reflection-based JSON: Cronlyn.Workflows is not NativeAOT or trim compatible.";

        /// <summary>
        /// Registers a durable workflow under <paramref name="name"/>, as version 1. It runs as a job of that name (one execution per resume, never
        /// two at once for the same workflow run); <paramref name="configure"/> sets that job's options (retry policy, queue, timeout).
        /// </summary>
        [RequiresUnreferencedCode(CronlynWorkflowExtensions.ReflectionJson)]
        [RequiresDynamicCode(CronlynWorkflowExtensions.ReflectionJson)]
        public static CronlynBuilder AddWorkflow<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TWorkflow, TInput>(
            this CronlynBuilder cronlyn, string name, Action<JobBuilder>? configure = null)
            where TWorkflow : class, IWorkflow<TInput>
            => cronlyn.AddWorkflow<TWorkflow, TInput>(name, 1, configure);

        /// <summary>
        /// Registers version <paramref name="version"/> of the durable workflow <paramref name="name"/>. A run records the version it started with
        /// (that of the type passed to <c>StartAsync</c>) and resumes only with it: keep an old version registered next to the new one until its
        /// runs finish; a run whose version is gone fails with <c>CRN-WORKFLOW-VERSION-MISSING</c>. The versions of a name share one job, whose
        /// options come from the first registration of the name.
        /// </summary>
        [RequiresUnreferencedCode(CronlynWorkflowExtensions.ReflectionJson)]
        [RequiresDynamicCode(CronlynWorkflowExtensions.ReflectionJson)]
        public static CronlynBuilder AddWorkflow<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TWorkflow, TInput>(
            this CronlynBuilder cronlyn, string name, int version, Action<JobBuilder>? configure = null)
            where TWorkflow : class, IWorkflow<TInput>
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
            var existing = cronlyn.Services.Where(s => s.ServiceType == typeof(WorkflowDefinition))
                .Select(s => (WorkflowDefinition)s.ImplementationInstance!).Where(w => w.Name == name).ToList();
            if (existing.Any(w => w.Version == version))
            {
                throw new InvalidOperationException($"Version {version} of workflow '{name}' is already registered.");
            }

            cronlyn.Services.TryAddScoped<TWorkflow>();
            cronlyn.Services.TryAddScoped(services => new WorkflowClient(
                services.GetRequiredService<IJobStorage>(),
                services.GetRequiredService<IJobScheduler>(),
                services.GetServices<WorkflowDefinition>(),
                services.GetRequiredService<TimeProvider>(),
                services.GetRequiredService<CronlynBuilder>()));
            cronlyn.Services.TryAddScoped(ApprovalService.Create);
            cronlyn.Services.AddSingleton(new WorkflowDefinition(name, typeof(TWorkflow), typeof(TInput))
            {
                Version = version,
                Run = (services, input, workflow, cancellationToken) => services.GetRequiredService<TWorkflow>()
                    .RunAsync(JsonSerializer.Deserialize<TInput>(input ?? "null", WorkflowStore.Json)!, workflow, cancellationToken),
            });
            return existing.Count > 0 ? cronlyn : cronlyn.AddJob<WorkflowJob, WorkflowRun>(name, WorkflowJsonContext.Default.WorkflowRun, job =>
            {
                job.LimitConcurrency(1, run => run.WorkflowId);
                configure?.Invoke(job);
            });
        }
    }
}
