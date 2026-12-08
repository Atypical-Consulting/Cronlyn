using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Schema;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cronlyn.Remote;

/// <summary>The operation ids: the MCP tool names, also the HTTP API's operation ids and the audit log's actions for remote calls.</summary>
internal static class OperationIds
{
    public const string ListJobs = "list_jobs";
    public const string GetJob = "get_job";
    public const string GetExecutionLogs = "get_execution_logs";
    public const string ExplainFailure = "explain_failure";
    public const string DiagnoseJob = "diagnose_job";
    public const string DiagnoseJobType = "diagnose_job_type";
    public const string ListJobTypes = "list_job_types";
    public const string ListQueues = "list_queues";
    public const string ListNodes = "list_nodes";
    public const string GetHealth = "get_health";
    public const string ListApprovals = "list_approvals";
    public const string ListAudit = "list_audit";
    public const string ScheduleJob = "schedule_job";
    public const string ScheduleJobs = "schedule_jobs";
    public const string UpdateJob = "update_job";
    public const string TriggerJob = "trigger_job";
    public const string RetryJob = "retry_job";
    public const string RetryJobs = "retry_jobs";
    public const string CancelJob = "cancel_job";
    public const string CancelJobs = "cancel_jobs";
    public const string DeleteJob = "delete_job";
    public const string DeleteJobs = "delete_jobs";
    public const string PauseJob = "pause_job";
    public const string ResumeJob = "resume_job";
    public const string PauseQueue = "pause_queue";
    public const string ResumeQueue = "resume_queue";
    public const string BackfillJob = "backfill_job";
    public const string ListRecurringJobs = "list_recurring_jobs";
    public const string GetRecurringJob = "get_recurring_job";
    public const string ScheduleRecurringJob = "schedule_recurring_job";
    public const string RemoveRecurringJob = "remove_recurring_job";
    public const string PreviewRecurringJob = "preview_recurring_job";
    public const string Approve = "approve";
    public const string Reject = "reject";
    public const string StreamEvents = "stream_events";

    /// <summary>The operations that change many jobs, a page per call: each job they may change counts against the change cap.</summary>
    public static bool IsBulk(string operation) => operation is RetryJobs or CancelJobs or DeleteJobs;
}

/// <summary>
/// What the MCP tools and the HTTP API do, once: they differ in how a call arrives, not in what it does. Permissions, rules on the named job,
/// the change cap, approvals and the audit are applied around each call by <see cref="RemoteGate"/>; lists and bulk calls apply the rules
/// to each job.
/// </summary>
internal sealed class RemoteOperations(
    IJobScheduler scheduler,
    IJobStorage storage,
    JobRegistry registry,
    SecretRedactor redactor,
    IFailureExplainer explainer,
    ApprovalService approvals,
    TimeProvider clock,
    CronlynAuthorization authorization,
    CronlynActor actor)
{
    /// <summary>The largest page and bulk call of the MCP tools, and the default page of the HTTP API.</summary>
    public const int PageSize = 50;

    /// <summary>The longest wait of <c>get_job</c>, in seconds.</summary>
    public const int MaxWaitSeconds = 60;

    private ClaimsPrincipal User => actor.User ?? new ClaimsPrincipal();

    // ---------------------------------------------------------------- reads

    public async Task<JobListPage> ListJobsAsync(JobFilter filter, string? cursor, int limit, int maxLimit, CancellationToken cancellationToken)
    {
        CheckTagFilter(filter.Tags);
        var page = await storage.QueryJobsAsync(JobScheduler.ToQuery(filter, null) with { Cursor = cursor, Limit = Math.Clamp(limit, 1, maxLimit) }, cancellationToken);
        // ponytail: jobs an Authorize rule hides are dropped after paging, so a page can hold fewer items; filter in storage if that bothers callers.
        return new JobListPage([.. page.Items.Where(j => Allows(CronlynAction.Read, j)).Select(Summary)], page.NextCursor);
    }

    /// <summary>A job as a list shows it: the time of its state, and the node of a running job.</summary>
    internal static JobSummary Summary(JobExecution job) => job.State switch
    {
        JobState.Scheduled or JobState.Enqueued => new JobSummary(job.Id.ToString(), job.JobName, job.State, job.DueAt),
        JobState.Running => new JobSummary(job.Id.ToString(), job.JobName, job.State, null, job.StartedAt, job.NodeId),
        _ => new JobSummary(job.Id.ToString(), job.JobName, job.State, null, FinishedAt: job.FinishedAt),
    };

    public async Task<JobDetails> GetJobAsync(string jobId, int waitSeconds, CancellationToken cancellationToken)
    {
        var job = await FindJobAsync(jobId, cancellationToken);
        if (waitSeconds > 0)
        {
            job = await scheduler.WaitForCompletionAsync(job.Id, TimeSpan.FromSeconds(Math.Min(waitSeconds, MaxWaitSeconds)), cancellationToken)
                ?? throw NotFound($"No job with id '{jobId}'.");
        }

        var attempts = await storage.GetAttemptsAsync(job.Id, cancellationToken);
        var recurring = job.RecurringJobName is { } name ? await storage.GetRecurringJobAsync(name, cancellationToken) : null;
        return new JobDetails(
            job.Id.ToString(), job.JobName, job.State, job.Queue,
            authorization.ShowPayload(authorization.GetPermissions(User), job.Payload, redactor), job.CreatedAt, job.DueAt, job.StartedAt, job.FinishedAt,
            job.Attempt, job.ErrorCode, Redact(job.Result), job.RecurringJobName, recurring?.Schedule, recurring?.IsPaused, job.Tags,
            [.. attempts.Select(a => new AttemptSummary(a.Number, a.StartedAt, a.FinishedAt, a.Outcome, a.ExceptionType, Redact(a.ExceptionMessage), a.ErrorCode, a.Summary, a.Metrics))],
            job.NodeId);
    }

    public async Task<ExecutionLogs> GetExecutionLogsAsync(string jobId, int? attempt, string? cursor, int limit, CancellationToken cancellationToken)
    {
        var id = ParseJobId(jobId);
        // ponytail: the storage returns every line of the job and the page is cut here; add paging to IJobStorage.GetLogsAsync if logs grow huge.
        var logs = await storage.GetLogsAsync(id, attempt, cancellationToken);
        var skip = cursor is null ? 0 : int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ? offset : throw Invalid($"'{cursor}' is not a cursor of get_execution_logs.");
        var take = Math.Clamp(limit, 1, PageSize);
        return new ExecutionLogs(
            id.ToString(),
            [.. logs.Skip(skip).Take(take).Select(l => new ExecutionLogLine(l.Attempt, l.Timestamp, l.Level.ToString(), l.Category, Redact(l.Message)!, Redact(l.Exception)))],
            skip + take < logs.Count ? (skip + take).ToString(CultureInfo.InvariantCulture) : null);
    }

    public Task<FailureExplanation> ExplainFailureAsync(string jobId, CancellationToken cancellationToken)
        => explainer.ExplainAsync(ParseJobId(jobId), cancellationToken);

    public async Task<DiagnosisResult> DiagnoseAsync(string? jobName, string? jobId, CancellationToken cancellationToken)
    {
        var diagnosis = jobId is not null
            ? await scheduler.DiagnoseAsync(ParseJobId(jobId), cancellationToken) ?? throw NotFound($"No job with id '{jobId}'.")
            : await scheduler.DiagnoseAsync(jobName ?? throw Invalid("Pass jobName or jobId."), cancellationToken);
        return new DiagnosisResult(
            diagnosis.JobName, diagnosis.JobId?.ToString(), [.. diagnosis.Findings.Select(f => new DiagnosisItem(f.Check.ToString(), redactor.Redact(f.Message)))]);
    }

    public async Task<JobTypeList> ListJobTypesAsync(CancellationToken cancellationToken)
    {
        var items = new List<JobTypeInfo>();
        foreach (var job in registry.All.OrderBy(j => j.Name, StringComparer.Ordinal))
        {
            var queue = job.Options.Queue ?? "default";
            if (!authorization.RulesAllow(User, CronlynAction.Read, new JobTarget(job.Name, queue)))
            {
                continue;
            }

            JsonElement? schema = job.PayloadTypeInfo is { } typeInfo
                ? JsonElement.Parse(JsonSchemaExporter.GetJsonSchemaAsNode(typeInfo).ToJsonString())
                : null;
            var schedules = new List<ScheduleInfo>();
            string? cursor = null;
            do
            {
                var page = await storage.QueryRecurringJobsAsync(job.Name, cursor, JobScheduler.MaxPage, cancellationToken);
                foreach (var recurring in page.Items)
                {
                    schedules.Add(new ScheduleInfo(
                        recurring.Name, recurring.Schedule, recurring.IsPaused ? null : recurring.NextDueAt, recurring.LastOccurrence,
                        recurring.IsPaused, recurring.PausedBy, recurring.PausedAt, Redact(recurring.PauseReason)));
                }

                cursor = page.NextCursor;
            }
            while (cursor is not null);

            items.Add(new JobTypeInfo(job.Name, queue, authorization.ExposedJobs.Contains(job.Name), schema, schedules, job.Options.Retention));
        }

        return new JobTypeList(items);
    }

    /// <summary>The recurring jobs, of one job type or all, ordered by name, a page at a time; those an <c>Authorize</c> rule hides are left out.</summary>
    public async Task<RecurringJobList> ListRecurringJobsAsync(string? jobName, string? cursor, int limit, int maxLimit, CancellationToken cancellationToken)
    {
        var page = await scheduler.QueryRecurringJobsAsync(jobName, cursor, Math.Clamp(limit, 1, maxLimit), cancellationToken);
        // ponytail: recurring jobs an Authorize rule hides are dropped after paging, as list_jobs does.
        return new RecurringJobList([.. page.Items.Where(r => authorization.RulesAllow(User, CronlynAction.Read, TargetOf(r))).Select(Info)], page.NextCursor);
    }

    public async Task<RecurringJobInfo> GetRecurringJobAsync(string name, CancellationToken cancellationToken)
        => Info(await storage.GetRecurringJobAsync(name, cancellationToken) ?? throw RecurringNotFound(name));

    /// <summary>
    /// The next occurrences of a recurring job, its calendars applied: of <paramref name="schedule"/> for the job type <paramref name="jobName"/>
    /// when given (a schedule not stored yet), else of the stored recurring job.
    /// </summary>
    public async Task<RecurringPreview> PreviewRecurringJobAsync(string name, string? jobName, JsonElement? schedule, int count, CancellationToken cancellationToken)
    {
        if (count is < 1 or > MaxPreview)
        {
            throw Invalid($"'count' must be between 1 and {MaxPreview}; it is {count}.");
        }

        if (schedule is not { } element)
        {
            return jobName is not null
                ? throw Invalid("'jobName' goes with a 'schedule'; without one, the stored recurring job is previewed.")
                : new RecurringPreview(name, await scheduler.GetNextOccurrencesAsync(name, count, cancellationToken));
        }

        if (jobName is null || registry.Find(jobName) is null)
        {
            throw Invalid(jobName is null ? "'jobName' is required with a 'schedule'." : $"No job named '{jobName}' is registered.");
        }

        RecurringSchedule recurring;
        try
        {
            recurring = ScheduleMath.FromJson(element.GetRawText());
        }
        catch (JsonException exception)
        {
            throw Invalid($"The schedule is not valid: {exception.Message}");
        }

        return new RecurringPreview(name, await scheduler.GetNextOccurrencesAsync(name, jobName, recurring, count, cancellationToken));
    }

    /// <summary>The most occurrences a preview lists.</summary>
    public const int MaxPreview = 100;

    private RecurringJobInfo Info(RecurringJob r) => new(
        r.Name, r.JobName, r.Schedule, authorization.ShowPayload(authorization.GetPermissions(User), r.Payload, redactor), r.Source, r.IsPaused,
        Redact(r.PauseReason), r.PausedBy, r.PausedAt, r.CreatedAt, r.LastOccurrence, r.NextDueAt, r.OccurrenceCount, r.UpdatedAt, r.UpdatedBy);

    private JobTarget TargetOf(RecurringJob r) => new(r.JobName, registry.Find(r.JobName)?.Options.Queue ?? "default") { RecurringJobName = r.Name };

    private static CronlynException RecurringNotFound(string name) => new(
        CronlynErrorCodes.NotFound, $"No recurring job is named '{name}'.", "List the recurring jobs with list_recurring_jobs, and check the name.");

    public async Task<QueueList> ListQueuesAsync(CancellationToken cancellationToken)
    {
        var items = new List<QueueInfo>();
        foreach (var queue in await scheduler.GetQueuesAsync(cancellationToken))
        {
            var waiting = await storage.CountJobsAsync(new JobQuery { Queue = queue.Name, States = [JobState.Scheduled, JobState.Enqueued] }, cancellationToken);
            items.Add(new QueueInfo(queue.Name, waiting, queue.IsPaused, queue.PausedBy, queue.PausedAt, Redact(queue.PauseReason)));
        }

        return new QueueList(items);
    }

    public async Task<NodeList> ListNodesAsync(CancellationToken cancellationToken)
    {
        var items = new List<NodeSummary>();
        foreach (var node in await scheduler.GetNodesAsync(cancellationToken))
        {
            var running = await storage.CountJobsAsync(new JobQuery { NodeId = node.NodeId, States = [JobState.Running] }, cancellationToken);
            items.Add(new NodeSummary(node.NodeId, node.Status, node.Roles, node.Queues, node.StartedAt, node.LastHeartbeatAt, running));
        }

        return new NodeList(items);
    }

    public async Task<HealthResult> GetHealthAsync(CancellationToken cancellationToken)
    {
        var health = await scheduler.GetHealthAsync(cancellationToken);
        return new HealthResult(health.Status.ToString(), [.. health.Items.Select(i => new HealthItemInfo(i.Kind, i.Target, redactor.Redact(i.Message), i.Count, i.At))]);
    }

    public async Task<ApprovalList> ListApprovalsAsync(ApprovalState state, string? cursor, CancellationToken cancellationToken)
    {
        var visible = new List<ApprovalRequest>();
        var page = await approvals.QueryAsync(state, cursor, PageSize, cancellationToken);
        foreach (var approval in page.Items)
        {
            if (authorization.RulesAllow(User, CronlynAction.Read, await JobTargets.OfApprovalAsync(approval, storage, registry, cancellationToken)))
            {
                visible.Add(approval);
            }
        }

        return new ApprovalList([.. visible.Select(Summary)], page.NextCursor);
    }

    private static ApprovalSummary Summary(ApprovalRequest a)
        => new(a.Id, a.Source, a.RequestedBy, a.Action, a.Target, a.State, a.CreatedAt, a.ExpiresAt, $"approvals/{a.Id}");

    public async Task<AuditList> ListAuditAsync(AuditQuery query, CancellationToken cancellationToken)
    {
        var page = await storage.QueryAuditAsync(query with { Limit = Math.Clamp(query.Limit, 1, JobScheduler.MaxPage) }, cancellationToken);
        return new AuditList([.. page.Items.Select(e => e with { Arguments = Redact(e.Arguments), Result = Redact(e.Result) })], page.NextCursor);
    }

    // ---------------------------------------------------------------- changes

    public async Task<ScheduleJobResult> ScheduleJobAsync(
        string jobName, JsonElement? payload, JsonElement? schedule, string? recurringJobName, DateTimeOffset? runAt, int? delaySeconds, bool dryRun,
        EnqueueOptions? options, CancellationToken cancellationToken)
    {
        CheckExposed(jobName);

        var errors = new List<string>();
        if (registry.Find(jobName) is null)
        {
            errors.Add($"No job named '{jobName}' is registered.");
        }
        else if (PayloadError(jobName, payload) is { } payloadError)
        {
            errors.Add(payloadError);
        }

        if (new object?[] { schedule, runAt, delaySeconds }.Count(v => v is not null) > 1)
        {
            errors.Add("Give at most one of schedule, runAt and delaySeconds.");
        }

        if (schedule is null && recurringJobName is not null)
        {
            errors.Add("recurringJobName names a recurring job: give its schedule too.");
        }

        if (schedule is not null && (options?.SkipOn is not null || options?.PostponeOn is not null))
        {
            errors.Add("skipOn and postponeOn apply to a one-off run; for a recurring job, put them in the schedule.");
        }

        if (delaySeconds < 0)
        {
            errors.Add("delaySeconds cannot be negative.");
        }

        if (options?.Tags is { Count: > 0 } tags)
        {
            if (schedule is not null)
            {
                errors.Add("'tags' apply to one execution: give them with runAt, delaySeconds or neither, not with a schedule.");
            }

            try
            {
                JobTags.Validate(jobName, tags);
            }
            catch (CronlynException e)
            {
                errors.Add(e.Message);
            }
        }

        RecurringSchedule? recurring = null;
        if (schedule is { } element)
        {
            try
            {
                recurring = ScheduleMath.FromJson(element.GetRawText());
            }
            catch (JsonException exception)
            {
                errors.Add($"The schedule is not valid: {exception.Message}");
            }
        }

        var name = recurringJobName ?? jobName;
        IReadOnlyList<DateTimeOffset> occurrences = [];
        var code = CronlynErrorCodes.InvalidRequest;
        if (recurring is not null && errors.Count == 0)
        {
            try
            {
                occurrences = await scheduler.GetNextOccurrencesAsync(name, jobName, recurring, 5, cancellationToken);
            }
            catch (CronlynException exception) when (exception.Code is CronlynErrorCodes.ScheduleInvalid or CronlynErrorCodes.InvalidRequest)
            {
                // An invalid schedule keeps its code (CRN-SCHED-INVALID), so a remote client gets what a node throws.
                errors.Add(exception.Message);
                code = exception.Code;
            }
        }

        if (dryRun || errors.Count > 0)
        {
            return errors.Count > 0 && !dryRun
                ? throw new CronlynException(code, string.Join(" ", errors), FixArguments)
                : new ScheduleJobResult(DryRun: true, Valid: errors.Count == 0, errors, JobId: null, occurrences);
        }

        if (recurring is not null)
        {
            var change = await scheduler.AddOrUpdateRecurringAsync(name, jobName, recurring, payload, cancellationToken);
            return new ScheduleJobResult(DryRun: false, Valid: true, [], JobId: null, occurrences, Change: change.ToString().ToLowerInvariant());
        }

        var id = runAt is not null || delaySeconds is not null
            ? await scheduler.ScheduleAsync(jobName, payload, runAt ?? clock.GetUtcNow().AddSeconds(delaySeconds!.Value), options, cancellationToken)
            : await scheduler.EnqueueAsync(jobName, payload, options, cancellationToken);
        return new ScheduleJobResult(DryRun: false, Valid: true, [], id.ToString(), occurrences);
    }

    /// <summary>One job of <c>schedule_jobs</c>, read from its item of the body.</summary>
    internal sealed record BatchItem(string JobName, JsonElement? Payload, DateTimeOffset? RunAt, int? DelaySeconds, EnqueueOptions Options);

    /// <summary>
    /// <c>schedule_jobs</c>: checks every job as <c>schedule_job</c> does (exposed, registered, allowed by the rules, payload, tags, due time),
    /// then stores them all in one transaction, or none; an error names the job's index. A dry run checks and stores nothing.
    /// </summary>
    public async Task<ScheduleJobsResult> ScheduleJobsAsync(IReadOnlyList<BatchItem> jobs, bool dryRun, CancellationToken cancellationToken)
    {
        if (jobs.Count is 0 or > JobScheduler.MaxBatch)
        {
            throw Invalid($"'jobs' holds 1 to {JobScheduler.MaxBatch} jobs; this batch has {jobs.Count}.");
        }

        var requests = new List<JobRequest>(jobs.Count);
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            try
            {
                CheckExposed(job.JobName);
                var target = await JobTargets.OfNameAsync(job.JobName, storage, registry, cancellationToken);
                if (!authorization.RulesAllow(User, CronlynAction.Schedule, target))
                {
                    throw RemoteGate.ForbiddenByRule(OperationIds.ScheduleJobs, target);
                }

                var errors = new List<string>();
                if (registry.Find(job.JobName) is null)
                {
                    errors.Add($"No job named '{job.JobName}' is registered.");
                }
                else if (PayloadError(job.JobName, job.Payload) is { } payloadError)
                {
                    errors.Add(payloadError);
                }

                if (job.RunAt is not null && job.DelaySeconds is not null)
                {
                    errors.Add("Give at most one of runAt and delaySeconds.");
                }

                if (job.DelaySeconds < 0)
                {
                    errors.Add("delaySeconds cannot be negative.");
                }

                if (job.Options.Tags is { Count: > 0 } tags)
                {
                    JobTags.Validate(job.JobName, tags);
                }

                if (errors.Count > 0)
                {
                    throw Invalid(string.Join(" ", errors));
                }
            }
            catch (CronlynException e)
            {
                throw new CronlynException(e.Code, $"jobs[{i}]: {e.Message}", e.Fix, e);
            }

            requests.Add(new JobRequest(job.JobName, job.Payload, job.Options, job.RunAt ?? (job.DelaySeconds is { } delay ? clock.GetUtcNow().AddSeconds(delay) : null)));
        }

        if (dryRun)
        {
            return new ScheduleJobsResult(DryRun: true, [.. requests.Select(_ => new ScheduledJob(null, Created: true))]);
        }

        // The node's scheduler tells which jobs an idempotency key already held; another IJobScheduler only gives the ids.
        IReadOnlyList<ScheduledJob> stored = scheduler is JobScheduler node
            ? [.. (await node.EnqueueManyCoreAsync(requests, cancellationToken)).Select(r => new ScheduledJob(r.Id.ToString(), r.Created))]
            : [.. (await scheduler.EnqueueManyAsync(requests, cancellationToken)).Select(id => new ScheduledJob(id.ToString(), Created: true))];
        return new ScheduleJobsResult(DryRun: false, stored);
    }

    public async Task<UpdateJobResult> UpdateJobAsync(string jobId, DateTimeOffset? runAt, JsonElement? payload, bool dryRun, CancellationToken cancellationToken)
    {
        var job = await FindJobAsync(jobId, cancellationToken);
        if (payload is not null)
        {
            // A new payload is a new job of that type: the same exposed list as scheduling. It keeps a result delivery's
            // <job>:send, never exposed, from POSTing a body of the caller's choosing signed with the owner's secret.
            CheckExposed(job.JobName);
        }

        if (job.State is not (JobState.Scheduled or JobState.Enqueued))
        {
            throw NotPending(job);
        }

        var errors = new List<string>();
        if (runAt is null && payload is null)
        {
            errors.Add("Give runAt, payload or both.");
        }

        if (PayloadError(job.JobName, payload) is { } payloadError)
        {
            errors.Add(payloadError);
        }

        var now = clock.GetUtcNow();
        var due = runAt is { } at ? (at > now ? at : now) : job.DueAt;
        if (dryRun || errors.Count > 0)
        {
            return errors.Count > 0 && !dryRun
                ? throw Invalid(string.Join(" ", errors))
                : new UpdateJobResult(job.Id.ToString(), DryRun: true, Valid: errors.Count == 0, errors, due);
        }

        if (!await scheduler.UpdateAsync(job.Id, runAt, payload, cancellationToken))
        {
            throw await storage.GetJobAsync(job.Id, cancellationToken) is { } now2 ? NotPending(now2) : NotFound($"No job with id '{jobId}'.");
        }

        return new UpdateJobResult(job.Id.ToString(), DryRun: false, Valid: true, [], (await storage.GetJobAsync(job.Id, cancellationToken))?.DueAt ?? due);
    }

    private static CronlynException NotPending(JobExecution job) => new(
        CronlynErrorCodes.JobState,
        $"The job {job.Id} is {job.State}: only a job that has not started (Scheduled or Enqueued) can be changed.",
        "Schedule a new job instead, or cancel this one first.");

    public async Task<TriggerJobResult> TriggerJobAsync(string name, bool dryRun, CancellationToken cancellationToken)
    {
        if (await storage.GetRecurringJobAsync(name, cancellationToken) is null)
        {
            throw NotFound($"No recurring job named '{name}'.");
        }

        return dryRun
            ? new TriggerJobResult(name, DryRun: true, Valid: true, [], null)
            : new TriggerJobResult(name, DryRun: false, Valid: true, [], (await scheduler.TriggerRecurringAsync(name, cancellationToken)).ToString());
    }

    public async Task<ActionResult> RetryJobAsync(string jobId, bool dryRun, CancellationToken cancellationToken)
    {
        var job = await FindJobAsync(jobId, cancellationToken);
        string[] errors = JobScheduler.Replayable.Contains(job.State)
            ? []
            : [$"Only a dead-lettered, cancelled, expired or skipped job can run again; this one is {job.State}."];
        return await ActAsync(job.Id.ToString(), errors, dryRun, async () =>
        {
            if (!await scheduler.RetryAsync(job.Id, cancellationToken))
            {
                throw new CronlynException(CronlynErrorCodes.JobState, $"The job {job.Id} changed state before it could run again.", "Check its current state with get_job.");
            }
        }, CronlynErrorCodes.JobState);
    }

    public async Task<CancelJobResult> CancelJobAsync(string jobId, bool dryRun, CancellationToken cancellationToken)
    {
        var job = await FindJobAsync(jobId, cancellationToken);
        if (dryRun)
        {
            var would = job.State switch
            {
                JobState.Scheduled or JobState.Enqueued => CancelResult.Cancelled,
                JobState.Running => CancelResult.Requested,
                _ => CancelResult.AlreadyFinished,
            };
            return new CancelJobResult(job.Id.ToString(), DryRun: true, Valid: true, [], would);
        }

        return new CancelJobResult(job.Id.ToString(), DryRun: false, Valid: true, [], await scheduler.CancelAsync(job.Id, cancellationToken));
    }

    public async Task<ActionResult> DeleteJobAsync(string jobId, bool dryRun, CancellationToken cancellationToken)
    {
        var job = await FindJobAsync(jobId, cancellationToken);
        return await ActAsync(job.Id.ToString(), [], dryRun, () => scheduler.DeleteAsync(job.Id, cancellationToken));
    }

    public Task<ActionResult> PauseQueueAsync(string queue, bool resume, string? reason, bool dryRun, CancellationToken cancellationToken)
    {
        // Any name is accepted: a remote host may not register every job, so it does not know every queue the workers claim from.
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(queue))
        {
            errors.Add("The queue name is empty.");
        }

        AddReasonError(errors, resume, reason);
        return ActAsync(queue, [.. errors], dryRun, () => resume
            ? scheduler.ResumeQueueAsync(queue, cancellationToken)
            : scheduler.PauseQueueAsync(queue, reason, cancellationToken));
    }

    public async Task<ActionResult> PauseJobAsync(string name, bool resume, string? reason, bool dryRun, CancellationToken cancellationToken)
    {
        if (await storage.GetRecurringJobAsync(name, cancellationToken) is null)
        {
            if (!dryRun)
            {
                throw NotFound($"No recurring job named '{name}'.");
            }

            return new ActionResult(name, DryRun: true, Valid: false, [$"No recurring job named '{name}'."]);
        }

        var errors = new List<string>();
        AddReasonError(errors, resume, reason);
        return await ActAsync(name, [.. errors], dryRun, () => resume
            ? scheduler.ResumeRecurringAsync(name, cancellationToken)
            : scheduler.PauseRecurringAsync(name, reason, cancellationToken));
    }

    /// <summary>Removes a recurring job added at runtime; one declared in code or configuration is refused with CRN-RECURRING-DECLARED.</summary>
    public async Task<ActionResult> RemoveRecurringJobAsync(string name, bool dryRun, CancellationToken cancellationToken)
    {
        if (await storage.GetRecurringJobAsync(name, cancellationToken) is not { } recurring)
        {
            return dryRun ? new ActionResult(name, DryRun: true, Valid: false, [$"No recurring job is named '{name}'."]) : throw RecurringNotFound(name);
        }

        if (dryRun)
        {
            string[] errors = recurring.Source == RecurringJobSource.Runtime
                ? []
                : [$"The recurring job '{name}' is declared in {recurring.Source.ToString().ToLowerInvariant()}: the next start would bring it back."];
            return new ActionResult(name, DryRun: true, Valid: errors.Length == 0, errors);
        }

        // The scheduler refuses a declared one (CRN-RECURRING-DECLARED) and audits the removal.
        return await scheduler.RemoveRecurringAsync(name, cancellationToken)
            ? new ActionResult(name, DryRun: false, Valid: true, [])
            : throw RecurringNotFound(name);
    }

    private static void AddReasonError(List<string> errors, bool resume, string? reason)
    {
        if (resume && reason is not null)
        {
            errors.Add("A resume takes no reason.");
        }
        else if (reason?.Length > JobScheduler.MaxPauseReason)
        {
            errors.Add($"The reason has {reason.Length} characters; at most {JobScheduler.MaxPauseReason} are kept.");
        }
    }

    public async Task<BackfillJobResult> BackfillJobAsync(string name, DateTimeOffset from, DateTimeOffset to, bool dryRun, CancellationToken cancellationToken)
    {
        if (await storage.GetRecurringJobAsync(name, cancellationToken) is null)
        {
            throw NotFound($"No recurring job named '{name}'.");
        }

        var result = await scheduler.BackfillAsync(name, from, to, dryRun, cancellationToken);
        return new BackfillJobResult(name, dryRun, result.Occurrences, result.Created);
    }

    public async Task<ApprovalSummary> DecideAsync(long id, bool approve, string? comment, CancellationToken cancellationToken)
    {
        if (await approvals.GetAsync(id, cancellationToken) is null)
        {
            throw NotFound($"No approval request with id {id}.");
        }

        return Summary(approve
            ? await approvals.ApproveAsync(id, User, comment, cancellationToken)
            : await approvals.RejectAsync(id, User, comment, cancellationToken));
    }

    // ---------------------------------------------------------------- bulk changes

    /// <summary>
    /// One page of a bulk change, oldest first: the jobs that match <paramref name="filter"/> (in the operation's default states without a
    /// state), created before the time of the first call (carried by the cursor, so a job is changed once), that the rules allow.
    /// </summary>
    public async Task<BulkResult> BulkAsync(string operation, JobFilter filter, string? cursor, int limit, bool dryRun, CancellationToken cancellationToken)
    {
        var (action, defaults, allowed) = operation switch
        {
            OperationIds.RetryJobs => (CronlynAction.Retry, (JobState[])[JobState.DeadLettered], JobScheduler.Replayable),
            OperationIds.CancelJobs => (CronlynAction.Cancel, JobScheduler.Cancellable, JobScheduler.Cancellable),
            _ => (CronlynAction.Delete, (JobState[]?)null, (JobState[]?)null),
        };
        if (filter.IsEmpty)
        {
            throw Invalid($"{operation} needs at least one filter: jobName, state, queue, nodeId, recurringJobName, tags, createdAtOrAfter or createdBefore.");
        }

        CheckTagFilter(filter.Tags);

        if (filter.State is { } s && allowed is not null && !allowed.Contains(s))
        {
            throw Invalid($"{operation} does not apply to {s} jobs; use {string.Join(", ", allowed)}.");
        }

        var (pinned, after) = cursor is null ? (clock.GetUtcNow().AddTicks(1), null) : ParseCursor(operation, cursor);
        var query = JobScheduler.ToQuery(filter, defaults) with
        {
            CreatedBefore = filter.CreatedBefore is { } before && before < pinned ? before : pinned,
            OldestFirst = true,
            Cursor = after,
            Limit = Math.Clamp(limit, 1, PageSize),
        };
        var page = await storage.QueryJobsAsync(query, cancellationToken);

        var changed = new List<string>();
        foreach (var job in page.Items.Where(j => Allows(action, j)))
        {
            // A job changed (or deleted) by someone else since the query is skipped.
            if (dryRun || operation switch
            {
                OperationIds.RetryJobs => await scheduler.RetryAsync(job.Id, cancellationToken),
                OperationIds.CancelJobs => await scheduler.CancelAsync(job.Id, cancellationToken) is CancelResult.Cancelled or CancelResult.Requested,
                _ => await scheduler.DeleteAsync(job.Id, cancellationToken),
            })
            {
                changed.Add(job.Id.ToString());
            }
        }

        return new BulkResult(dryRun, changed, page.NextCursor is { } next ? FormatCursor(pinned, next) : null);
    }

    private static string FormatCursor(DateTimeOffset pinned, string after)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{pinned.UtcTicks}|{after}")));

    private static (DateTimeOffset Pinned, string After) ParseCursor(string operation, string cursor)
    {
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            var bar = text.IndexOf('|', StringComparison.Ordinal);
            return (new DateTimeOffset(long.Parse(text.AsSpan(0, bar), CultureInfo.InvariantCulture), TimeSpan.Zero), text[(bar + 1)..]);
        }
        catch (Exception e) when (e is FormatException or ArgumentOutOfRangeException or OverflowException)
        {
            throw Invalid($"cursor is not a nextCursor of {operation}; pass the nextCursor of the previous call as it is, or no cursor to start over.");
        }
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Refuses a job type that is not exposed to remote callers (<see cref="CronlynErrorCodes.JobNotExposed"/>).</summary>
    private void CheckExposed(string jobName)
    {
        if (!authorization.ExposedJobs.Contains(jobName))
        {
            throw new CronlynException(
                CronlynErrorCodes.JobNotExposed,
                $"The job type '{jobName}' is not exposed to remote callers.",
                $"If agents may schedule it, add it to the exposed job types: cronlyn.AddSecurity(s => s.ExposeJobs(\"{jobName}\")).");
        }
    }

    /// <summary>Refuses a tag filter pair no job can carry (a key or value that breaks the tag rules).</summary>
    private static void CheckTagFilter(IReadOnlyDictionary<string, string>? tags)
    {
        foreach (var (key, value) in tags ?? new Dictionary<string, string>(StringComparer.Ordinal))
        {
            if (!JobTags.IsValidName(key) || string.IsNullOrEmpty(value) || value.Length > JobTags.MaxValueLength)
            {
                throw Invalid(
                    $"The tag '{key}' matches no job: a tag key has 1 to {JobTags.MaxKeyLength} letters, digits, '.', '_' or '-' (not starting with " +
                    $"'{JobTags.ReservedPrefix}'), and its value 1 to {JobTags.MaxValueLength} characters.");
            }
        }
    }

    /// <summary>The <c>Authorize</c> rules for the caller on one job (the permission was checked before the call).</summary>
    private bool Allows(CronlynAction action, JobExecution job) => authorization.RulesAllow(User, action, JobTargets.Of(job));

    /// <summary>A change: with <paramref name="dryRun"/> the validation result only; otherwise refused with <paramref name="code"/> when <paramref name="errors"/> is not empty.</summary>
    private static async Task<ActionResult> ActAsync(string target, string[] errors, bool dryRun, Func<Task> act, string code = CronlynErrorCodes.InvalidRequest)
    {
        if (dryRun)
        {
            return new ActionResult(target, DryRun: true, Valid: errors.Length == 0, errors);
        }

        if (errors.Length > 0)
        {
            throw new CronlynException(code, string.Join(" ", errors), code == CronlynErrorCodes.InvalidRequest ? FixArguments : "Check the job's current state or name with get_job or list_jobs.");
        }

        await act();
        return new ActionResult(target, DryRun: false, Valid: true, []);
    }

    /// <summary>Why <paramref name="payload"/> does not fit the payload type of <paramref name="jobName"/>, or null when it does.</summary>
    private string? PayloadError(string jobName, JsonElement? payload)
    {
        if (payload is not { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } element || registry.Find(jobName) is not { } definition)
        {
            return null;
        }

        if (definition.PayloadTypeInfo is null)
        {
            return $"The job '{jobName}' takes no payload.";
        }

        try
        {
            JsonSerializer.Deserialize(element.GetRawText(), definition.PayloadTypeInfo);
            return null;
        }
        catch (JsonException e)
        {
            return $"The payload does not match the payload type of '{jobName}': {e.Message}";
        }
    }

    private async Task<JobExecution> FindJobAsync(string jobId, CancellationToken cancellationToken)
        => await storage.GetJobAsync(ParseJobId(jobId), cancellationToken) ?? throw NotFound($"No job with id '{jobId}'.");

    private static JobId ParseJobId(string jobId)
        => JobId.TryParse(jobId, out var id) ? id : throw Invalid($"'{jobId}' is not a job id.");

    internal const string FixArguments = "Fix the arguments (see the operation's input schema) and call again.";

    internal static CronlynException Invalid(string message) => new(CronlynErrorCodes.InvalidRequest, message, FixArguments);

    internal static CronlynException NotFound(string message) => new(CronlynErrorCodes.NotFound, message, "Check the id or name with list_jobs or get_job.");

    private string? Redact(string? text) => text is null ? null : redactor.Redact(text);

    /// <summary>The status names of <see cref="HealthStatus"/>, for callers that read them.</summary>
    internal static HealthStatus ParseStatus(string status) => Enum.Parse<HealthStatus>(status);
}
