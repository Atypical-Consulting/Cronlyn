using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Cronos;
using ModelContextProtocol.Server;

namespace Cronlyn.Mcp;

/// <summary>The MCP tools. Permissions, error results and the audit log are applied around every call by <see cref="CronlynMcpExtensions.AddMcp"/>.</summary>
[McpServerToolType]
internal sealed class CronlynMcpTools(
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
    private const int PageSize = 50;

    internal static JsonSerializerOptions SerializerOptions { get; } = new(ModelContextProtocol.McpJsonUtilities.DefaultOptions)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    [McpServerTool(Name = McpToolNames.ListJobs, ReadOnly = true, UseStructuredContent = true)]
    [Description("Lists jobs, newest first, at most 50 per page. Pass the returned cursor to get the next page.")]
    public async Task<JobListPage> ListJobsAsync(
        [Description("Only jobs of this job name.")] string? jobName = null,
        [Description("Only jobs in this state.")] JobState? state = null,
        [Description(TagsFilterDescription)] Dictionary<string, string>? tags = null,
        [Description("The cursor of the page to read, from a previous call.")] string? cursor = null,
        [Description("Items per page, 1 to 50.")] int limit = PageSize,
        CancellationToken cancellationToken = default)
    {
        var page = await storage.QueryJobsAsync(new JobQuery
        {
            JobName = jobName,
            States = state is { } s ? [s] : null,
            Tags = TagFilter(tags),
            Cursor = cursor,
            Limit = Math.Clamp(limit, 1, PageSize),
        }, cancellationToken);
        // ponytail: jobs an Authorize rule hides are dropped after paging, so a page can hold fewer items; filter in storage if that bothers agents.
        return new JobListPage(
            [.. page.Items.Where(j => Allows(CronlynAction.Read, j)).Select(j => new JobSummary(j.Id.ToString(), j.JobName, j.State, j.State is JobState.Scheduled or JobState.Enqueued ? j.DueAt : null))],
            page.NextCursor);
    }

    [McpServerTool(Name = McpToolNames.GetJob, ReadOnly = true, UseStructuredContent = true)]
    [Description("One job in full: state, tags, attempts (each with its run report: summary and metrics), schedule, result.")]
    public async Task<JobDetails> GetJobAsync([Description("The job id.")] string jobId, CancellationToken cancellationToken = default)
    {
        var job = await FindJobAsync(jobId, cancellationToken);
        var attempts = await storage.GetAttemptsAsync(job.Id, cancellationToken);
        var recurring = job.RecurringJobName is { } name ? await storage.GetRecurringJobAsync(name, cancellationToken) : null;
        return new JobDetails(
            job.Id.ToString(), job.JobName, job.State, job.Queue,
            authorization.ShowPayload(authorization.GetPermissions(actor.User ?? new()), job.Payload, redactor), job.CreatedAt, job.DueAt, job.StartedAt, job.FinishedAt,
            job.Attempt, job.ErrorCode, Redact(job.Result), job.RecurringJobName, recurring?.Cron, recurring?.TimeZone, recurring?.IsPaused, job.Tags,
            [.. attempts.Select(a => new AttemptSummary(a.Number, a.StartedAt, a.FinishedAt, a.Outcome, a.ExceptionType, Redact(a.ExceptionMessage), a.ErrorCode, a.Summary, a.Metrics))]);
    }

    [McpServerTool(Name = McpToolNames.GetExecutionLogs, ReadOnly = true, UseStructuredContent = true)]
    [Description("The log lines of a job's executions, oldest first, secrets redacted, at most 50 per page. Pass the returned cursor to get the next page.")]
    public async Task<ExecutionLogs> GetExecutionLogsAsync(
        [Description("The job id.")] string jobId,
        [Description("Only the lines of this attempt.")] int? attempt = null,
        [Description("The cursor of the page to read, from a previous call.")] string? cursor = null,
        [Description("Lines per page, 1 to 50.")] int limit = PageSize,
        CancellationToken cancellationToken = default)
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

    [McpServerTool(Name = McpToolNames.ExplainFailure, ReadOnly = true, UseStructuredContent = true)]
    [Description("A short explanation of why a job failed: summary, probable cause, suggested fixes, and the attempts and log lines it is based on.")]
    public Task<FailureExplanation> ExplainFailureAsync([Description("The job id.")] string jobId, CancellationToken cancellationToken = default)
        => explainer.ExplainAsync(ParseJobId(jobId), cancellationToken);

    [McpServerTool(Name = McpToolNames.ScheduleJob, UseStructuredContent = true)]
    [Description("Enqueues, delays or schedules an exposed job type, with optional tags. Give at most one of cron, runAt and delaySeconds; none enqueues it now. dryRun=true changes nothing and returns the validation result and, for a cron, the next 5 occurrences.")]
    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "approvalRequestId is part of the tool schema; the approval filter reads it from the call arguments.")]
    public async Task<ScheduleJobResult> ScheduleJobAsync(
        [Description("The job type (its registered name).")] string jobName,
        [Description("The payload, as JSON.")] JsonElement? payload = null,
        [Description("A recurring schedule: cron with 5 fields, or 6 with seconds first.")] string? cron = null,
        [Description("The IANA time zone of the cron. UTC by default.")] string? timeZone = null,
        [Description("Run once at this instant.")] DateTimeOffset? runAt = null,
        [Description("Run once after this many seconds.")] int? delaySeconds = null,
        [Description("Tags to find the job again, for example {\"order\": \"981\"}: at most 20, visible to every reader, never secrets. Not for a cron.")] Dictionary<string, string>? tags = null,
        [Description("Validate and simulate only; nothing is scheduled.")] bool dryRun = false,
        [Description("The id of an approved approval request, when the operator's policy requires approval for this tool.")] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
    {
        if (!authorization.ExposedJobs.Contains(jobName))
        {
            throw new CronlynException(
                CronlynErrorCodes.JobNotExposed,
                $"The job type '{jobName}' is not exposed to remote callers.",
                $"If agents may schedule it, add it to the exposed job types: cronlyn.AddSecurity(s => s.ExposeJobs(\"{jobName}\")).");
        }

        var errors = new List<string>();
        if (registry.Find(jobName) is null)
        {
            errors.Add($"No job named '{jobName}' is registered.");
        }

        if (new object?[] { cron, runAt, delaySeconds }.Count(v => v is not null) > 1)
        {
            errors.Add("Give at most one of cron, runAt and delaySeconds.");
        }

        if (delaySeconds < 0)
        {
            errors.Add("delaySeconds cannot be negative.");
        }

        if (tags is { Count: > 0 })
        {
            if (cron is not null)
            {
                errors.Add("'tags' apply to one execution: give them with runAt, delaySeconds or neither, not with a cron.");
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

        IReadOnlyList<DateTimeOffset> occurrences = [];
        if (cron is not null)
        {
            try
            {
                occurrences = NextOccurrences(cron, timeZone, 5);
            }
            catch (Exception e) when (e is CronFormatException or TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                errors.Add(e.Message);
            }
        }

        if (dryRun || errors.Count > 0)
        {
            return errors.Count > 0 && !dryRun
                ? throw Invalid(string.Join(" ", errors))
                : new ScheduleJobResult(DryRun: true, Valid: errors.Count == 0, errors, JobId: null, occurrences);
        }

        JobId? id = null;
        var options = tags is { Count: > 0 } ? new EnqueueOptions { Tags = tags } : null;
        if (cron is not null)
        {
            await scheduler.ScheduleRecurringAsync(jobName, cron, timeZone, payload, cancellationToken);
        }
        else if (runAt is not null || delaySeconds is not null)
        {
            id = await scheduler.ScheduleAsync(jobName, payload, runAt ?? clock.GetUtcNow().AddSeconds(delaySeconds!.Value), options, cancellationToken);
        }
        else
        {
            id = await scheduler.EnqueueAsync(jobName, payload, options, cancellationToken);
        }

        return new ScheduleJobResult(DryRun: false, Valid: true, [], id?.ToString(), occurrences);
    }

    [McpServerTool(Name = McpToolNames.RetryJob, Idempotent = true, UseStructuredContent = true)]
    [Description("Runs a dead-lettered, cancelled, expired or skipped job again, with a fresh retry budget. dryRun=true changes nothing and returns the validation result.")]
    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "approvalRequestId is part of the tool schema; the approval filter reads it from the call arguments.")]
    public async Task<ActionResult> RetryJobAsync(
        [Description("The job id.")] string jobId,
        [Description("Validate only; nothing changes.")] bool dryRun = false,
        [Description("The id of an approved approval request, when the operator's policy requires approval for this tool.")] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
    {
        var job = await FindJobAsync(jobId, cancellationToken);
        string[] errors = job.State is JobState.DeadLettered or JobState.Cancelled or JobState.Expired or JobState.Skipped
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

    [McpServerTool(Name = McpToolNames.DiagnoseJob, ReadOnly = true, UseStructuredContent = true)]
    [Description("Why a job has not run, or does not run yet: paused, queue paused, missed occurrence, overlap or holiday skip, no live node with its role, concurrency or rate limit, LLM limits, expiry, not due. Pass jobName, or jobId for one execution.")]
    public async Task<DiagnosisResult> DiagnoseJobAsync(
        [Description("The job's name.")] string? jobName = null,
        [Description("One execution's id, instead of jobName.")] string? jobId = null,
        CancellationToken cancellationToken = default)
    {
        var diagnosis = jobId is not null
            ? await scheduler.DiagnoseAsync(ParseJobId(jobId), cancellationToken) ?? throw NotFound($"No job with id '{jobId}'.")
            : await scheduler.DiagnoseAsync(jobName ?? throw Invalid("Pass jobName or jobId."), cancellationToken);
        return new DiagnosisResult(
            diagnosis.JobName, diagnosis.JobId?.ToString(), [.. diagnosis.Findings.Select(f => new DiagnosisItem(f.Check.ToString(), redactor.Redact(f.Message)))]);
    }

    [McpServerTool(Name = McpToolNames.BackfillJob, Idempotent = true, UseStructuredContent = true)]
    [Description("Creates one execution per occurrence of a recurring job between from and to (both included, both in the past, at most 1000). An occurrence that already has an execution gets none, so calling it again creates nothing. dryRun=true lists the occurrences and creates nothing.")]
    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "approvalRequestId is part of the tool schema; the approval filter reads it from the call arguments.")]
    public async Task<BackfillJobResult> BackfillJobAsync(
        [Description("The recurring job's name.")] string name,
        [Description("The start of the range, ISO 8601, included.")] DateTimeOffset from,
        [Description("The end of the range, ISO 8601, included; not in the future.")] DateTimeOffset to,
        [Description("List the occurrences only; nothing is created.")] bool dryRun = false,
        [Description("The id of an approved approval request, when the operator's policy requires approval for this tool.")] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
    {
        if (await storage.GetRecurringJobAsync(name, cancellationToken) is null)
        {
            throw NotFound($"No recurring job named '{name}'.");
        }

        var result = await scheduler.BackfillAsync(name, from, to, dryRun, cancellationToken);
        return new BackfillJobResult(name, dryRun, result.Occurrences, result.Created);
    }

    [McpServerTool(Name = McpToolNames.PauseQueue, Idempotent = true, UseStructuredContent = true)]
    [Description("Pauses a queue: none of its jobs starts until it is resumed with resume=true; running jobs finish. dryRun=true changes nothing and returns the validation result.")]
    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "approvalRequestId is part of the tool schema; the approval filter reads it from the call arguments.")]
    public Task<ActionResult> PauseQueueAsync(
        [Description("The queue's name.")] string queue,
        [Description("Resume instead of pausing.")] bool resume = false,
        [Description("Validate only; nothing changes.")] bool dryRun = false,
        [Description("The id of an approved approval request, when the operator's policy requires approval for this tool.")] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
    {
        // Any name is accepted: the MCP host may not register every job, so it does not know every queue the workers claim from.
        string[] errors = string.IsNullOrWhiteSpace(queue) ? ["The queue name is empty."] : [];
        return ActAsync(queue, errors, dryRun, () => resume
            ? scheduler.ResumeQueueAsync(queue, cancellationToken)
            : scheduler.PauseQueueAsync(queue, reason: null, cancellationToken));
    }

    [McpServerTool(Name = McpToolNames.PauseJob, Idempotent = true, UseStructuredContent = true)]
    [Description("Pauses a recurring job, or resumes it with resume=true. dryRun=true changes nothing and returns the validation result.")]
    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "approvalRequestId is part of the tool schema; the approval filter reads it from the call arguments.")]
    public async Task<ActionResult> PauseJobAsync(
        [Description("The recurring job's name.")] string name,
        [Description("Resume instead of pausing.")] bool resume = false,
        [Description("Validate only; nothing changes.")] bool dryRun = false,
        [Description("The id of an approved approval request, when the operator's policy requires approval for this tool.")] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
    {
        string[] errors = await storage.GetRecurringJobAsync(name, cancellationToken) is null ? [$"No recurring job named '{name}'."] : [];
        return await ActAsync(name, errors, dryRun, () => resume
            ? scheduler.ResumeRecurringAsync(name, cancellationToken)
            : scheduler.PauseRecurringAsync(name, reason: null, cancellationToken), CronlynErrorCodes.NotFound);
    }

    [McpServerTool(Name = McpToolNames.DeleteJob, Destructive = true, UseStructuredContent = true)]
    [Description("Deletes a job with its attempts and logs. dryRun=true changes nothing and returns the validation result.")]
    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "approvalRequestId is part of the tool schema; the approval filter reads it from the call arguments.")]
    public async Task<ActionResult> DeleteJobAsync(
        [Description("The job id.")] string jobId,
        [Description("Validate only; nothing changes.")] bool dryRun = false,
        [Description("The id of an approved approval request, when the operator's policy requires approval for this tool.")] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
    {
        var job = await FindJobAsync(jobId, cancellationToken);
        return await ActAsync(job.Id.ToString(), [], dryRun, () => scheduler.DeleteAsync(job.Id, cancellationToken));
    }

    [McpServerTool(Name = McpToolNames.ListApprovals, ReadOnly = true, UseStructuredContent = true)]
    [Description("Approval requests, newest first, at most 50 per page: agents' destructive calls and workflow approval steps waiting for a human. Each has a link to its dashboard page, relative to the dashboard's path. Pass the returned cursor to get the next page.")]
    public async Task<ApprovalList> ListApprovalsAsync(
        [Description("Only requests in this state. Pending by default.")] ApprovalState state = ApprovalState.Pending,
        [Description("The cursor of the page to read, from a previous call.")] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var visible = new List<ApprovalRequest>();
        var page = await approvals.QueryAsync(state, cursor, PageSize, cancellationToken);
        foreach (var approval in page.Items)
        {
            var target = await JobTargets.OfApprovalAsync(approval, storage, registry, cancellationToken);
            if (authorization.RulesAllow(actor.User ?? new System.Security.Claims.ClaimsPrincipal(), CronlynAction.Read, target))
            {
                visible.Add(approval);
            }
        }

        return new ApprovalList([.. visible.Select(a => new ApprovalSummary(a.Id, a.Source, a.RequestedBy, a.Action, a.Target, a.State, a.CreatedAt, a.ExpiresAt, $"approvals/{a.Id}"))], page.NextCursor);
    }

    internal static CronlynException Forbidden(string tool, CronlynPermissions permission, bool configured) => new(
        CronlynErrorCodes.Forbidden,
        $"The tool '{tool}' needs the permission '{CronlynAuthorization.Name(permission)}', which this caller does not have.",
        configured
            ? $"Map one of the caller's roles, scopes or claims, or its API key, to CronlynPermissions.{permission} in cronlyn.AddSecurity(...)."
            : $"Configure cronlyn.AddSecurity(...) and map one of the caller's roles, scopes or claims, or an API key, to CronlynPermissions.{permission}.");

    internal static CronlynException ForbiddenByRule(string tool, JobTarget target) => new(
        CronlynErrorCodes.Forbidden,
        // Names what the caller gave (the id, not the job's name it resolves to): a refusal must not reveal a job the caller may not see.
        $"The tool '{tool}' is not allowed on '{target.Id?.ToString() ?? target.Name}' for this caller: an Authorize rule refuses it.",
        "Ask an operator whose rules allow it, or change the rule given to cronlyn.AddSecurity(s => s.Authorize(...)).");

    /// <summary>The <c>Authorize</c> rules for the caller on one job (the permission was checked before the call).</summary>
    private bool Allows(CronlynAction action, JobExecution job)
        => authorization.RulesAllow(actor.User ?? new System.Security.Claims.ClaimsPrincipal(), action, JobTargets.Of(job));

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

    private IReadOnlyList<DateTimeOffset> NextOccurrences(string cron, string? timeZone, int count)
    {
        var expression = CronExpression.Parse(cron, cron.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard);
        var zone = timeZone is null ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        return [.. expression.GetOccurrences(clock.GetUtcNow(), DateTimeOffset.MaxValue, zone, fromInclusive: false).Take(count)];
    }

    private async Task<JobExecution> FindJobAsync(string jobId, CancellationToken cancellationToken)
        => await storage.GetJobAsync(ParseJobId(jobId), cancellationToken) ?? throw NotFound($"No job with id '{jobId}'.");

    private static JobId ParseJobId(string jobId)
        => JobId.TryParse(jobId, out var id) ? id : throw Invalid($"'{jobId}' is not a job id.");

    private const string FixArguments = "Fix the arguments (see the tool's input schema) and call again.";

    internal static CronlynException Invalid(string message) => new(CronlynErrorCodes.InvalidRequest, message, FixArguments);

    private static CronlynException NotFound(string message) => new(CronlynErrorCodes.NotFound, message, "Check the id or name with list_jobs or get_job.");

    private string? Redact(string? text) => text is null ? null : redactor.Redact(text);

    private const string TagsFilterDescription = "Only jobs that carry every one of these tags, key and value matching exactly, for example {\"order\": \"981\"}.";

    /// <summary>A tag filter, or null for none; a pair no job can carry (a key or value that breaks the tag rules) is refused.</summary>
    private static Dictionary<string, string>? TagFilter(Dictionary<string, string>? tags)
    {
        if (tags is not { Count: > 0 })
        {
            return null;
        }

        foreach (var (key, value) in tags)
        {
            if (!JobTags.IsValidName(key) || string.IsNullOrEmpty(value) || value.Length > JobTags.MaxValueLength)
            {
                throw Invalid(
                    $"The tag '{key}' matches no job: a tag key has 1 to {JobTags.MaxKeyLength} letters, digits, '.', '_' or '-' (not starting with " +
                    $"'{JobTags.ReservedPrefix}'), and its value 1 to {JobTags.MaxValueLength} characters.");
            }
        }

        return tags;
    }

    [McpServerTool(Name = McpToolNames.RetryJobs, Idempotent = true, UseStructuredContent = true)]
    [Description("Runs again the jobs that match the filters (dead-lettered when state is left out), oldest first, at most 50 per call with a fresh retry budget each. Call again with cursor set to nextCursor until it is null. dryRun=true changes nothing and lists the jobs that would be replayed.")]
    [SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "approvalRequestId is part of the tool schema; the approval filter reads it from the call arguments.")]
    public async Task<BulkRetryResult> RetryJobsAsync(
        [Description("Only jobs of this job name.")] string? jobName = null,
        [Description("Only jobs in this queue.")] string? queue = null,
        [Description(TagsFilterDescription)] Dictionary<string, string>? tags = null,
        [Description("Only jobs created at or after this instant.")] DateTimeOffset? createdAtOrAfter = null,
        [Description("Only jobs created before this instant.")] DateTimeOffset? createdBefore = null,
        [Description("Only jobs in this state: DeadLettered (the default), Cancelled, Expired or Skipped.")] JobState? state = null,
        [Description("The nextCursor of the previous call, to continue the walk; null for the first call.")] string? cursor = null,
        [Description("Jobs per call, 1 to 50.")] int limit = PageSize,
        [Description("List only; nothing changes.")] bool dryRun = false,
        [Description("The id of an approved approval request, when the operator's policy requires approval for this tool.")] long? approvalRequestId = null,
        CancellationToken cancellationToken = default)
    {
        var filter = new JobFilter { JobName = jobName, Queue = queue, State = state, Tags = TagFilter(tags), CreatedAtOrAfter = createdAtOrAfter, CreatedBefore = createdBefore };
        if (filter.IsEmpty)
        {
            throw Invalid("retry_jobs needs at least one filter: jobName, queue, tags, state, createdAtOrAfter or createdBefore.");
        }

        if (state is { } s && !JobScheduler.Replayable.Contains(s))
        {
            throw Invalid($"retry_jobs does not apply to {s} jobs; use DeadLettered, Cancelled, Expired or Skipped.");
        }

        // The cursor carries the time of the first call, so a job replayed by one call is never replayed by the next ones, and a job
        // created meanwhile is left out. Jobs the Authorize rules hide from this caller are skipped: a page can then hold fewer jobs.
        var (pinned, after) = cursor is null ? (clock.GetUtcNow().AddTicks(1), null) : ParseCursor(cursor);
        var query = JobScheduler.ToQuery(filter, [JobState.DeadLettered]) with
        {
            CreatedBefore = createdBefore is { } before && before < pinned ? before : pinned,
            OldestFirst = true,
            Cursor = after,
            Limit = Math.Clamp(limit, 1, PageSize),
        };
        var page = await storage.QueryJobsAsync(query, cancellationToken);

        var replayed = new List<string>();
        foreach (var job in page.Items.Where(j => Allows(CronlynAction.Retry, j)))
        {
            if (dryRun)
            {
                replayed.Add(job.Id.ToString());
                continue;
            }

            // A job replayed (or deleted) by someone else since the query is skipped.
            if (await scheduler.RetryAsync(job.Id, cancellationToken))
            {
                replayed.Add(job.Id.ToString());
            }
        }

        return new BulkRetryResult(dryRun, replayed, page.NextCursor is { } next ? FormatCursor(pinned, next) : null);
    }

    private static string FormatCursor(DateTimeOffset pinned, string after)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{pinned.UtcTicks}|{after}")));

    private static (DateTimeOffset Pinned, string After) ParseCursor(string cursor)
    {
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            var bar = text.IndexOf('|', StringComparison.Ordinal);
            return (new DateTimeOffset(long.Parse(text.AsSpan(0, bar), CultureInfo.InvariantCulture), TimeSpan.Zero), text[(bar + 1)..]);
        }
        catch (Exception e) when (e is FormatException or ArgumentOutOfRangeException or OverflowException)
        {
            throw Invalid("cursor is not a nextCursor of retry_jobs; pass the nextCursor of the previous call as it is, or no cursor to start over.");
        }
    }
}

/// <summary>A page of <c>list_jobs</c>: only what an agent needs to pick a job, to keep its context window small.</summary>
internal sealed record JobListPage(IReadOnlyList<JobSummary> Items, string? NextCursor);

internal sealed record JobSummary(string Id, string Name, JobState State, DateTimeOffset? NextRunAt);

/// <summary>The result of <c>diagnose_job</c>: the execution the findings are about, if any, and each reason found, the most blocking first.</summary>
internal sealed record DiagnosisResult(string JobName, string? JobId, IReadOnlyList<DiagnosisItem> Findings);

/// <summary>One reason of <c>diagnose_job</c>: the check (<c>Paused</c>, <c>RateLimit</c>...) and a sentence.</summary>
internal sealed record DiagnosisItem(string Check, string Message);

/// <summary>The result of <c>backfill_job</c>: the range's occurrences and how many executions were created (0 for a dry run).</summary>
/// <remarks>With <see cref="ApprovalRequestId"/>, the call needs a human approval first and nothing was created.</remarks>
internal sealed record BackfillJobResult(string Name, bool DryRun, IReadOnlyList<DateTimeOffset> Occurrences, int Created, long? ApprovalRequestId = null);

internal sealed record JobDetails(
    string Id, string Name, JobState State, string Queue, string? Payload, DateTimeOffset CreatedAt, DateTimeOffset DueAt,
    DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, int Attempt, string? ErrorCode, string? Result,
    string? RecurringJobName, string? Cron, string? TimeZone, bool? IsPaused, IReadOnlyDictionary<string, string> Tags, IReadOnlyList<AttemptSummary> Attempts);

/// <summary>One attempt of <c>get_job</c>, with its run report: the summary (redacted when saved) and the named metrics the job recorded.</summary>
internal sealed record AttemptSummary(
    int Number, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, AttemptOutcome? Outcome, string? ExceptionType, string? ExceptionMessage, string? ErrorCode,
    string? Summary, IReadOnlyDictionary<string, double> Metrics);

/// <summary>A page of <c>get_execution_logs</c>: pass <see cref="NextCursor"/> back for the next lines; null on the last page.</summary>
internal sealed record ExecutionLogs(string JobId, IReadOnlyList<ExecutionLogLine> Lines, string? NextCursor);

internal sealed record ExecutionLogLine(int Attempt, DateTimeOffset Timestamp, string Level, string? Category, string Message, string? Exception);

/// <summary>The result of <c>schedule_job</c>. With <see cref="DryRun"/>, nothing was scheduled.</summary>
/// <remarks>With <see cref="ApprovalRequestId"/>, the call needs a human approval first and nothing was scheduled.</remarks>
internal sealed record ScheduleJobResult(bool DryRun, bool Valid, IReadOnlyList<string> Errors, string? JobId, IReadOnlyList<DateTimeOffset> NextOccurrences, long? ApprovalRequestId = null);

/// <summary>The result of <c>retry_job</c>, <c>pause_job</c> and <c>delete_job</c>. With <see cref="DryRun"/>, nothing changed.</summary>
/// <remarks>With <see cref="ApprovalRequestId"/>, the call needs a human approval first and nothing changed.</remarks>
internal sealed record ActionResult(string Target, bool DryRun, bool Valid, IReadOnlyList<string> Errors, long? ApprovalRequestId = null);

/// <summary>The result of <c>retry_jobs</c>: the jobs replayed by this call (with <see cref="DryRun"/>, the jobs that would be), and how many more match.</summary>
/// <remarks>With <see cref="ApprovalRequestId"/>, the call needs a human approval first and nothing was replayed.</remarks>
/// <summary>A page of <c>retry_jobs</c>: pass <see cref="NextCursor"/> back as <c>cursor</c> for the next page; null once every job was walked.</summary>
internal sealed record BulkRetryResult(bool DryRun, IReadOnlyList<string> JobIds, string? NextCursor, long? ApprovalRequestId = null);

/// <summary>A page of <c>list_approvals</c>: pass <see cref="NextCursor"/> back for the next page; null on the last page.</summary>
internal sealed record ApprovalList(IReadOnlyList<ApprovalSummary> Items, string? NextCursor);

internal sealed record ApprovalSummary(
    long Id, string Source, string RequestedBy, string Action, string? Target, ApprovalState State, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, string Link);
