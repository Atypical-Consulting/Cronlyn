using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Dashboard;

// BL0013: the authentication state is read again on every call, never cached, so it cannot go stale.
#pragma warning disable BL0013

/// <summary>
/// Every action that changes a job goes through here, in the circuit's scope. It is refused (and the refusal audited) unless the user has
/// the action's permission and every <c>Authorize</c> rule allows it, whatever the UI shows. Without <c>cronlyn.Security</c>, the dashboard
/// only answers local requests, which can do every job action. The scheduler records each action in the audit log with
/// <see cref="CronlynActor"/>, set here to the operator. Approval decisions go through <see cref="ApprovalService"/>, which applies the same model.
/// </summary>
internal sealed class DashboardActions(
    IJobScheduler scheduler,
    IJobStorage storage,
    JobRegistry registry,
    CronlynActor actor,
    AuthenticationStateProvider authenticationState,
    CronlynAuthorization authorization,
    ApprovalService approvals,
    TimeProvider clock,
    IServiceProvider services)
{
    public const string Source = "dashboard";

    /// <summary>What a local request can do while <c>cronlyn.Security</c> is not configured, or keeps the local dashboard: the endpoint already refused remote ones.</summary>
    private const CronlynPermissions LocalPermissions =
        CronlynPermissions.JobsRead | CronlynPermissions.JobsWrite | CronlynPermissions.JobsDelete | CronlynPermissions.AuditRead;

    /// <summary>True when some <c>Authorize</c> rule may hide jobs: only then do pages resolve the queue of each recurring job.</summary>
    public bool HasRules => authorization.Rules.Count > 0;

    /// <summary>The current user and their permissions.</summary>
    public async Task<(ClaimsPrincipal User, CronlynPermissions Permissions)> AccessAsync()
    {
        var user = await UserAsync();
        return (user, authorization.GetPermissions(user) | (authorization.IsConfigured && !authorization.KeepLocalDashboard ? CronlynPermissions.None : LocalPermissions));
    }

    /// <summary>Whether <paramref name="access"/> allows <paramref name="action"/> on <paramref name="job"/>: the same check as the actions below.</summary>
    public bool Allows((ClaimsPrincipal User, CronlynPermissions Permissions) access, CronlynAction action, JobTarget job)
        => access.Permissions.HasFlag(CronlynAuthorization.RequiredPermission(action)) && authorization.RulesAllow(access.User, action, job);

    /// <summary>A job type by name, else the recurring job of that name (its job type, with <see cref="JobTarget.RecurringJobName"/>).</summary>
    public async Task<JobTarget> TargetAsync(string name)
        => registry.Find(name) is null ? await RecurringTargetAsync(name) : await JobTargets.OfNameAsync(name, storage, registry);

    /// <summary>A recurring job: its job type's target, with its name in <see cref="JobTarget.RecurringJobName"/> for the <c>Authorize</c> rules.</summary>
    public async Task<JobTarget> TargetAsync(RecurringJob job)
        => await JobTargets.OfNameAsync(job.JobName, storage, registry) with { RecurringJobName = job.Name };

    /// <summary>The recurring job <paramref name="name"/>, or the job of that name when there is none (the action then reports it).</summary>
    private async Task<JobTarget> RecurringTargetAsync(string name)
        => await storage.GetRecurringJobAsync(name) is { } job ? await TargetAsync(job) : await JobTargets.OfNameAsync(name, storage, registry);

    public Task<JobTarget> TargetAsync(ApprovalRequest request) => JobTargets.OfApprovalAsync(request, storage, registry);

    /// <summary>
    /// The job each audit entry is about, for the <c>Authorize</c> rules, in the order of <paramref name="entries"/>: an approval's job, an
    /// execution (a deleted one keeps its id and an unknown queue), or a job type or recurring job by name. Null for an entry about no single
    /// job (a bulk replay call). The executions of the page are read in one storage call, each approval and name once.
    /// </summary>
    public async Task<IReadOnlyList<JobTarget?>> TargetsAsync(IReadOnlyList<AuditEntry> entries)
    {
        static bool IsApproval(AuditEntry e, out long id)
        {
            id = 0;
            return e.Action is "approve" or "reject" && long.TryParse(e.Target, NumberStyles.None, CultureInfo.InvariantCulture, out id);
        }

        var ids = entries.Select(e => !IsApproval(e, out _) && JobId.TryParse(e.Target, out var id) ? id : (JobId?)null).OfType<JobId>().ToHashSet();
        var jobs = ids.Count == 0 ? [] : (await storage.GetJobsAsync(ids)).ToDictionary(j => j.Id);
        var byName = new Dictionary<string, JobTarget>(StringComparer.Ordinal);
        var byApproval = new Dictionary<long, JobTarget?>();
        var targets = new List<JobTarget?>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.Target is not { } target)
            {
                targets.Add(null);
                continue;
            }

            if (IsApproval(entry, out var approvalId))
            {
                if (!byApproval.TryGetValue(approvalId, out var approvalTarget))
                {
                    byApproval[approvalId] = approvalTarget = await approvals.GetAsync(approvalId) is { } approval ? await TargetAsync(approval) : null;
                }

                if (approvalTarget is not null)
                {
                    targets.Add(approvalTarget);
                    continue;
                }
            }

            if (JobId.TryParse(target, out var jobId))
            {
                targets.Add(jobs.TryGetValue(jobId, out var job) ? JobTargets.Of(job) : new JobTarget(target, null, jobId));
                continue;
            }

            if (!byName.TryGetValue(target, out var named))
            {
                byName[target] = named = await TargetAsync(target);
            }

            targets.Add(named);
        }

        return targets;
    }

    public async Task RetryAsync(JobId jobId) => await ActAsync(CronlynAction.Retry, await TargetAsync(jobId), "retry", () => scheduler.RetryAsync(jobId));

    public async Task CancelAsync(JobId jobId) => await ActAsync(CronlynAction.Cancel, await TargetAsync(jobId), "cancel", () => scheduler.CancelAsync(jobId));

    public async Task DeleteAsync(JobId jobId) => await ActAsync(CronlynAction.Delete, await TargetAsync(jobId), "delete", () => scheduler.DeleteAsync(jobId));

    /// <summary>Triggers a recurring job at once (its next scheduled run does not move); returns the execution it enqueued.</summary>
    public async Task<JobId> TriggerAsync(string name)
    {
        JobId id = default;
        await ActAsync(CronlynAction.Trigger, await RecurringTargetAsync(name), "trigger", async () => id = await scheduler.TriggerRecurringAsync(name));
        return id;
    }

    public async Task PauseAsync(string name, string? reason = null)
        => await ActAsync(CronlynAction.Pause, await RecurringTargetAsync(name), "pause", () => scheduler.PauseRecurringAsync(name, reason));

    public async Task ResumeAsync(string name) => await ActAsync(CronlynAction.Resume, await RecurringTargetAsync(name), "resume", () => scheduler.ResumeRecurringAsync(name));

    /// <summary>Removes a recurring job added at runtime, with the Unschedule permission and rules; the scheduler audits it.</summary>
    public async Task RemoveAsync(string name)
        => await ActAsync(CronlynAction.Unschedule, await RecurringTargetAsync(name), "remove-recurring", () => scheduler.RemoveRecurringAsync(name));

    /// <summary>Backfills a past range of a recurring job (a dry run with <paramref name="dryRun"/>), with the Trigger permission and rules.</summary>
    public async Task<BackfillResult> BackfillAsync(string name, DateTimeOffset first, DateTimeOffset last, bool dryRun)
    {
        BackfillResult? result = null;
        await ActAsync(CronlynAction.Trigger, await RecurringTargetAsync(name), "backfill", async () => result = await scheduler.BackfillAsync(name, first, last, dryRun));
        return result!;
    }

    /// <summary>The target of an action on a whole queue, for the <c>Authorize</c> rules.</summary>
    public static JobTarget QueueTarget(string queue) => new(JobTargets.AnyJob, queue);

    public async Task PauseQueueAsync(string queue, string? reason = null)
        => await ActAsync(CronlynAction.Pause, QueueTarget(queue), "pause-queue", () => scheduler.PauseQueueAsync(queue, reason));

    /// <summary>
    /// "Run again" on a succeeded job: enqueues a new execution of the same job with its payload, queue and tenant (the succeeded one stays
    /// as it was), audited as <c>run-again</c> on the succeeded job with the new job's id, which it returns. Needs <c>jobs:write</c>, like any enqueue.
    /// </summary>
    public async Task<JobId> RunAgainAsync(JobId jobId)
    {
        var job = await storage.GetJobAsync(jobId);
        JobId id = default;
        await ActAsync(CronlynAction.Schedule, job is null ? new JobTarget(jobId.ToString(), null, jobId) : JobTargets.Of(job), "run-again", async () =>
        {
            if (job is not { State: JobState.Succeeded })
            {
                throw new InvalidOperationException("Only a succeeded execution runs again; retry a failed one instead.");
            }

            id = await scheduler.EnqueueAsync(
                job.JobName, job.Payload is null ? null : JsonElement.Parse(job.Payload), new EnqueueOptions { Queue = job.Queue, Tenant = job.Tenant });
            await storage.AppendAuditAsync(new AuditEntry
            {
                Timestamp = clock.GetUtcNow(),
                Actor = actor.Name,
                Source = Source,
                Action = "run-again",
                Target = jobId.ToString(),
                Result = id.ToString(),
                Succeeded = true,
            });
        });
        return id;
    }

    /// <summary>Why a job that takes a payload has no Run now: the page shows it on the disabled button, and the server refuses with it.</summary>
    public const string RunNowNeedsNoPayload = "This job takes a payload: open one of its executions and use Run again or Retry.";

    /// <summary>
    /// "Run now" on an on-demand job: enqueues a new execution without a payload on the job's queue, audited as <c>run-now</c> on the job with
    /// the new job's id. Needs <c>jobs:write</c>, like any enqueue; a job that takes a payload is refused, since there is none to give it.
    /// </summary>
    public async Task RunNowAsync(string jobName)
        => await ActAsync(CronlynAction.Schedule, await TargetAsync(jobName), "run-now", async () =>
        {
            if (registry.Find(jobName) is { PayloadType: not null })
            {
                throw new InvalidOperationException(RunNowNeedsNoPayload);
            }

            var id = await scheduler.EnqueueAsync(jobName);
            await storage.AppendAuditAsync(new AuditEntry
            {
                Timestamp = clock.GetUtcNow(),
                Actor = actor.Name,
                Source = Source,
                Action = "run-now",
                Target = jobName,
                Result = id.ToString(),
                Succeeded = true,
            });
        });

    public async Task ResumeQueueAsync(string queue) => await ActAsync(CronlynAction.Resume, QueueTarget(queue), "resume-queue", () => scheduler.ResumeQueueAsync(queue));

    /// <summary>Gives a recurring job with a cron schedule a new cron and time zone, keeping its payload and the rest of its schedule; an interval schedule is refused.</summary>
    public async Task ChangeScheduleAsync(string name, string cron, string? timeZone)
        => await ActAsync(CronlynAction.ChangeSchedule, await RecurringTargetAsync(name), "update-schedule", async () =>
        {
            var current = await scheduler.GetRecurringJobAsync(name)
                ?? throw new CronlynException(CronlynErrorCodes.NotFound, $"No recurring job is named '{name}'.", "Reload the page.");
            // Only a cron schedule is edited here: an interval is never silently turned into a cron.
            if (current.Schedule.Cron is null)
            {
                throw new CronlynException(
                    CronlynErrorCodes.ScheduleInvalid,
                    $"The dashboard changes only a cron schedule, and '{name}' has an interval: nothing changed.",
                    "Change it in the code or configuration that declares it, with the MCP tool schedule_job, or with AddOrUpdateRecurringAsync.");
            }

            using var payload = current.Payload is null ? null : JsonDocument.Parse(current.Payload);
            var schedule = current.Schedule with { Cron = cron, TimeZone = timeZone };
            await scheduler.AddOrUpdateRecurringAsync(name, current.JobName, schedule, payload?.RootElement);
        });

    /// <summary>The alert channels by name and type (Slack, Teams, Webhook), in registration order, never their URLs; empty without alerts.</summary>
    public IReadOnlyList<(string Name, string Type)> AlertChannels
        => services.GetService<CronlynBuilder>() is { } options ? [.. options.Alerts.Channels.Select(c => (c.Name, c.Type.ToString()))] : [];

    /// <summary>The registered jobs that send their alerts to <paramref name="channel"/> (<c>AlertChannels</c>), by name ordinal.</summary>
    public IReadOnlyList<string> AlertedJobs(string channel)
        => [.. registry.All.Where(j => j.Options.AlertChannels?.Contains(channel, StringComparer.Ordinal) == true).Select(j => j.Name).Order(StringComparer.Ordinal)];

    /// <summary>The channels every job without channels of its own alerts (<c>DefaultChannels</c>).</summary>
    public IReadOnlyList<string> DefaultAlertChannels => services.GetService<CronlynBuilder>()?.Alerts.DefaultChannels ?? [];

    /// <summary>
    /// Posts a test message to an alert channel; needs <c>jobs:write</c>. <see cref="AlertService"/> audits it with the operator as actor; a
    /// refusal is audited here, with the channel as target.
    /// </summary>
    public Task SendTestAlertAsync(string channel)
        => ActAsync(CronlynAction.Trigger, null, "send-test-alert", () => services.GetRequiredService<AlertService>().SendTestAsync(channel), channel);

    /// <summary>How many of the jobs that match <paramref name="filter"/> a bulk <paramref name="kind"/> would change for this user: with rules, only those they allow.</summary>
    public async Task<long> CountChangeableAsync(BulkKind kind, JobQuery filter)
    {
        if (BulkQuery(kind, filter) is not { } query)
        {
            return 0;
        }

        if (!HasRules)
        {
            return await storage.CountJobsAsync(query);
        }

        // ponytail: with rules, every matching job is read to check them; filter in storage if bulk changes grow large.
        var access = await AccessAsync();
        long count = 0;
        string? cursor = null;
        do
        {
            var page = await storage.QueryJobsAsync(query with { Cursor = cursor, Limit = JobScheduler.MaxPage });
            count += page.Items.Count(j => Allows(access, Action(kind), JobTargets.Of(j)));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return count;
    }

    /// <summary>
    /// The next page of at most <see cref="BulkPageSize"/> jobs that match <paramref name="filter"/> in a state <paramref name="kind"/> applies to,
    /// oldest first, created before <paramref name="createdBefore"/> (the run's start: a job created meanwhile is left out). The keyset cursor
    /// means changing a page never shifts the next. Refused, and audited, without <c>jobs:write</c>.
    /// </summary>
    public async Task<BulkPage> PageAsync(BulkKind kind, JobQuery filter, DateTimeOffset createdBefore, string? cursor)
    {
        var result = new BulkPage([], null);
        await ActAsync(Action(kind), null, AuditAction(kind), async () =>
        {
            if (BulkQuery(kind, filter) is { } query)
            {
                var before = query.CreatedBefore is { } end && end < createdBefore ? end : createdBefore;
                var page = await storage.QueryJobsAsync(query with { CreatedBefore = before, Cursor = cursor, Limit = BulkPageSize });
                result = new BulkPage([.. page.Items.Select(j => j.Id)], page.NextCursor);
            }
        });
        return result;
    }

    /// <summary>
    /// Retries or cancels each of <paramref name="ids"/> that is in a state <paramref name="kind"/> applies to and that the rules let the user
    /// change; returns the jobs it changed, as they were before. The scheduler audits each one with the operator as actor. A job someone else
    /// changed meanwhile is skipped. Refused, and audited, without <c>jobs:write</c>.
    /// </summary>
    public async Task<IReadOnlyList<JobExecution>> ChangeAsync(BulkKind kind, IReadOnlyList<JobId> ids)
    {
        var changed = new List<JobExecution>();
        var action = Action(kind);
        await ActAsync(action, null, AuditAction(kind), async () =>
        {
            var access = await AccessAsync();
            var jobs = (await storage.GetJobsAsync(ids)).ToDictionary(j => j.Id);
            foreach (var id in ids)
            {
                if (!jobs.TryGetValue(id, out var job) || !States(kind).Contains(job.State) || !Allows(access, action, JobTargets.Of(job)))
                {
                    continue;
                }

                var done = kind == BulkKind.Retry
                    ? await scheduler.RetryAsync(id)
                    : await scheduler.CancelAsync(id) is CancelResult.Cancelled or CancelResult.Requested;
                if (done)
                {
                    changed.Add(job);
                }
            }
        });
        return changed;
    }

    /// <summary>The page size of a bulk retry or cancel: each page is changed, and its progress shown, before the next is read.</summary>
    public const int BulkPageSize = 50;

    /// <summary>The job page's "Retry all": replays, a page of 50 at a time, every dead-lettered job that matches the filter and that the rules let the user retry; returns how many.</summary>
    public async Task<int> RetryManyAsync(JobFilter filter)
    {
        var query = JobScheduler.ToQuery(filter, [JobState.DeadLettered]);
        var createdBefore = clock.GetUtcNow().AddTicks(1);
        var count = 0;
        string? cursor = null;
        do
        {
            var page = await PageAsync(BulkKind.Retry, query, createdBefore, cursor);
            count += (await ChangeAsync(BulkKind.Retry, page.Ids)).Count;
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return count;
    }

    /// <summary>How many jobs the job page's "Retry all" would replay for this user: with rules, only those they allow.</summary>
    public Task<long> CountRetryableAsync(JobFilter filter) => CountChangeableAsync(BulkKind.Retry, JobScheduler.ToQuery(filter, [JobState.DeadLettered]));

    private static CronlynAction Action(BulkKind kind) => kind == BulkKind.Retry ? CronlynAction.Retry : CronlynAction.Cancel;

    private static string AuditAction(BulkKind kind) => kind == BulkKind.Retry ? "retry" : "cancel";

    private static JobState[] States(BulkKind kind) => kind == BulkKind.Retry ? JobScheduler.Replayable : JobScheduler.Cancellable;

    /// <summary>The jobs of <paramref name="filter"/> in the states <paramref name="kind"/> applies to, oldest first; null when none can be.</summary>
    private static JobQuery? BulkQuery(BulkKind kind, JobQuery filter)
    {
        var states = States(kind);
        if (filter.States is { } wanted)
        {
            states = [.. states.Where(wanted.Contains)];
        }

        return states.Length == 0 ? null : filter with { States = states, OldestFirst = true, Cursor = null };
    }

    /// <summary>Whether the user may decide <paramref name="request"/>: the same rule <see cref="ApprovalService"/> enforces.</summary>
    public async Task<bool> CanDecideAsync(ApprovalRequest request)
        => authorization.IsAllowed(await UserAsync(), CronlynAction.Approve, await TargetAsync(request));

    /// <summary>Refused with <see cref="CronlynErrorCodes.ApprovalForbidden"/> (and audited) for a user who may not decide it.</summary>
    public Task<ApprovalRequest> ApproveAsync(long id, string? comment) => DecideAsync((user, ct) => approvals.ApproveAsync(id, user, comment, ct));

    public Task<ApprovalRequest> RejectAsync(long id, string? comment) => DecideAsync((user, ct) => approvals.RejectAsync(id, user, comment, ct));

    private async Task<ApprovalRequest> DecideAsync(Func<ClaimsPrincipal, CancellationToken, Task<ApprovalRequest>> decide)
    {
        var user = await UserAsync();
        (actor.Name, actor.Source, actor.User) = (user.Identity?.Name ?? "anonymous", Source, user);
        return await decide(user, CancellationToken.None);
    }

    private DateTimeOffset? _validatedAt;

    /// <summary>
    /// True once the circuit's user failed a revalidation (sign-in cookie expired, or a <c>RevalidateDashboardUser</c> check said no): from
    /// then on the user is anonymous here, and the pages reload so that the next request authenticates again.
    /// </summary>
    public bool SignedOut { get; private set; }

    /// <summary>
    /// The circuit's user, revalidated: the sign-in cookie's expiry on every call, the app's checks every
    /// <c>DashboardRevalidationInterval</c>. A circuit keeps the claims of the request that opened it, so this is what notices a revoked user.
    /// </summary>
    private async Task<ClaimsPrincipal> UserAsync()
    {
        var user = (await authenticationState.GetAuthenticationStateAsync()).User;
        if (SignedOut)
        {
            return new ClaimsPrincipal(new ClaimsIdentity());
        }

        if (!authorization.IsConfigured || user.Identity?.IsAuthenticated != true)
        {
            return user;
        }

        var now = clock.GetUtcNow();
        if (CookieExpiry.Of(user) is { } expires && now >= expires)
        {
            SignedOut = true;
        }
        else if (_validatedAt is not { } validated)
        {
            _validatedAt = now; // the request that opened the circuit just authenticated this user
        }
        else if (now - validated >= authorization.DashboardRevalidationInterval)
        {
            _validatedAt = now;
            foreach (var isValid in authorization.DashboardRevalidations)
            {
                if (!await isValid(user, services, CancellationToken.None))
                {
                    SignedOut = true;
                    break;
                }
            }
        }

        return SignedOut ? new ClaimsPrincipal(new ClaimsIdentity()) : user;
    }

    private async Task<JobTarget> TargetAsync(JobId jobId)
        => await storage.GetJobAsync(jobId) is { } job ? JobTargets.Of(job) : new JobTarget(jobId.ToString(), null, jobId);

    /// <summary>
    /// Runs <paramref name="act"/> as the operator, or refuses it: <paramref name="target"/> null checks the permission only, and a refusal is
    /// audited with <paramref name="auditTarget"/> as its target.
    /// </summary>
    private async Task ActAsync(CronlynAction action, JobTarget? target, string auditAction, Func<Task> act, string? auditTarget = null)
    {
        var access = await AccessAsync();
        (actor.Name, actor.Source, actor.User) = (access.User.Identity?.Name ?? "local", Source, access.User);
        var permission = CronlynAuthorization.RequiredPermission(action);
        if (!access.Permissions.HasFlag(permission) || (target is not null && !authorization.RulesAllow(access.User, action, target)))
        {
            var message = access.Permissions.HasFlag(permission)
                ? $"An Authorize rule refuses '{auditAction}' on '{target!.RecurringJobName ?? target.Name}' for this user."
                : $"'{auditAction}' needs the permission '{CronlynAuthorization.Name(permission)}', which this user does not have.";
            await storage.AppendAuditAsync(new AuditEntry
            {
                Timestamp = clock.GetUtcNow(),
                Actor = actor.Name,
                Source = Source,
                Action = auditAction,
                Target = target?.Id?.ToString() ?? (target is { Name: JobTargets.AnyJob } ? target.Queue : target?.RecurringJobName ?? target?.Name ?? auditTarget),
                Result = message,
                Succeeded = false,
            });
            throw new UnauthorizedAccessException(message);
        }

        await act();
    }
}

/// <summary>What a bulk change does to each job: <see cref="IJobScheduler.RetryAsync"/> or <see cref="IJobScheduler.CancelAsync"/>.</summary>
internal enum BulkKind
{
    /// <summary>Puts dead-lettered, cancelled, expired or skipped jobs back in their queue.</summary>
    Retry,

    /// <summary>Cancels scheduled, waiting or running jobs.</summary>
    Cancel,
}

/// <summary>One page of a bulk change: the ids it read, and the cursor of the next page (null on the last).</summary>
internal sealed record BulkPage(IReadOnlyList<JobId> Ids, string? NextCursor);
