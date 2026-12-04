using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Cronlyn.Storage;
using Cronlyn.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn.Workflows
{
    /// <summary>Starts workflows, reads their state and publishes external events. Registered as a scoped service by <c>AddWorkflow</c>.</summary>
    public sealed class WorkflowClient(
        IJobStorage storage, IJobScheduler jobs, IEnumerable<WorkflowDefinition> workflows, TimeProvider clock, CronlynBuilder options)
    {
        /// <summary>Starts a run of <typeparamref name="TWorkflow"/> with <paramref name="input"/> and returns its id. Its first step runs as soon as a worker is free.</summary>
        public async Task<string> StartAsync<TWorkflow>(object input, CancellationToken cancellationToken = default)
            where TWorkflow : class
        {
            var definition = workflows.FirstOrDefault(w => w.WorkflowType == typeof(TWorkflow))
                ?? throw new InvalidOperationException($"{typeof(TWorkflow).Name} is not registered. Call cronlyn.AddWorkflow<{typeof(TWorkflow).Name}, TInput>(\"name\").");
            if (!definition.InputType.IsInstanceOfType(input))
            {
                throw new ArgumentException($"Workflow '{definition.Name}' expects an input of type {definition.InputType.Name}.", nameof(input));
            }

            var now = clock.GetUtcNow();
            var instance = new WorkflowInstance
            {
                Id = Guid.CreateVersion7(now).ToString("N"),
                Name = definition.Name,
                State = WorkflowState.Running,
                Input = JsonSerializer.Serialize(input, definition.InputType, WorkflowStore.Json),
                CreatedAt = now,
                UpdatedAt = now,
                History = [new WorkflowEvent(now, WorkflowEventKind.Started)],
            };
            await new WorkflowStore(storage, instance.Id).SaveInstanceAsync(instance, cancellationToken);
            await ResumeAsync(definition.Name, instance.Id, cancellationToken);
            return instance.Id;
        }

        /// <summary>The workflow run with this id, or <see langword="null"/> when there is none.</summary>
        public Task<WorkflowInstance?> GetAsync(string workflowId, CancellationToken cancellationToken = default)
            => new WorkflowStore(storage, workflowId).GetInstanceAsync(cancellationToken);

        /// <summary>
        /// Publishes an event: the workflow waiting for <paramref name="eventName"/> with <paramref name="correlationId"/> resumes with
        /// <paramref name="payload"/>. A workflow that reaches the wait later receives it too, within the finished-execution retention (30 days by default).
        /// </summary>
        public async Task PublishEventAsync(string eventName, string correlationId, object? payload = null, CancellationToken cancellationToken = default)
        {
            var json = JsonSerializer.Serialize(payload, payload?.GetType() ?? typeof(object), WorkflowStore.Json);
            await WorkflowStore.SetEventAsync(storage, eventName, correlationId, json, clock.GetUtcNow() + options.Retention.Finished, cancellationToken);
            if (await WorkflowStore.GetWaiterAsync(storage, eventName, correlationId, cancellationToken) is { } workflowId
                && await GetAsync(workflowId, cancellationToken) is { } instance)
            {
                await ResumeAsync(instance.Name, workflowId, cancellationToken);
            }
        }

        private Task<JobId> ResumeAsync(string name, string workflowId, CancellationToken cancellationToken)
            => jobs.EnqueueAsync(name, JsonDocument.Parse(WorkflowStore.ResumePayload(workflowId)).RootElement, cancellationToken: cancellationToken);
    }

    /// <summary>Runs (or replays) a workflow. Each resume is one execution of this job; a wait ends the execution successfully.</summary>
    internal sealed class WorkflowJob<TWorkflow, TInput>(
        TWorkflow workflow, IJobStorage storage, IJobScheduler jobs, ApprovalService approvals, TimeProvider clock) : IJob<WorkflowRun>
        where TWorkflow : class, IWorkflow<TInput>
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

            var input = JsonSerializer.Deserialize<TInput>(instance.Input ?? "null", WorkflowStore.Json)!;
            var workflowContext = new WorkflowContext(store, instance, approvals, jobs, clock);
            try
            {
                await workflow.RunAsync(input, workflowContext, cancellationToken);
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
        }
    }
}

namespace Cronlyn
{
    /// <summary>Registers durable workflows (<c>AddWorkflow</c>).</summary>
    public static class CronlynWorkflowExtensions
    {
        /// <summary>
        /// Registers a durable workflow under <paramref name="name"/>. It runs as a job of that name (one execution per resume, never two at once
        /// for the same workflow run); <paramref name="configure"/> sets that job's options (retry policy, queue, timeout).
        /// </summary>
        public static CronlynBuilder AddWorkflow<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TWorkflow, TInput>(
            this CronlynBuilder cronlyn, string name, Action<JobBuilder>? configure = null)
            where TWorkflow : class, IWorkflow<TInput>
        {
            cronlyn.Services.TryAddScoped<TWorkflow>();
            cronlyn.Services.TryAddScoped<WorkflowClient>();
            cronlyn.Services.TryAddScoped<ApprovalService>();
            cronlyn.Services.AddSingleton(new WorkflowDefinition(name, typeof(TWorkflow), typeof(TInput)));
            return cronlyn.AddJob<WorkflowJob<TWorkflow, TInput>, WorkflowRun>(name, WorkflowJsonContext.Default.WorkflowRun, job =>
            {
                job.LimitConcurrency(1, run => run.WorkflowId);
                configure?.Invoke(job);
            });
        }
    }
}
