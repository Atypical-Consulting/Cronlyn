using System.Globalization;
using System.Security.Claims;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Components.Authorization;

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
    TimeProvider clock)
{
    public const string Source = "dashboard";

    /// <summary>What a local request can do while <c>cronlyn.Security</c> is not configured: the endpoint already refused remote ones.</summary>
    private const CronlynPermissions LocalPermissions =
        CronlynPermissions.JobsRead | CronlynPermissions.JobsWrite | CronlynPermissions.JobsDelete | CronlynPermissions.AuditRead;

    /// <summary>True when some <c>Authorize</c> rule may hide jobs: only then do pages resolve the queue of each recurring job.</summary>
    public bool HasRules => authorization.Rules.Count > 0;

    /// <summary>The current user and their permissions.</summary>
    public async Task<(ClaimsPrincipal User, CronlynPermissions Permissions)> AccessAsync()
    {
        var user = await UserAsync();
        return (user, authorization.GetPermissions(user) | (authorization.IsConfigured ? CronlynPermissions.None : LocalPermissions));
    }

    /// <summary>Whether <paramref name="access"/> allows <paramref name="action"/> on <paramref name="job"/>: the same check as the actions below.</summary>
    public bool Allows((ClaimsPrincipal User, CronlynPermissions Permissions) access, CronlynAction action, JobTarget job)
        => access.Permissions.HasFlag(CronlynAuthorization.RequiredPermission(action)) && authorization.RulesAllow(access.User, action, job);

    public Task<JobTarget> TargetAsync(string jobName) => JobTargets.OfNameAsync(jobName, storage, registry);

    public Task<JobTarget> TargetAsync(ApprovalRequest request) => JobTargets.OfApprovalAsync(request, storage, registry);

    /// <summary>
    /// The job an audit entry is about, for the <c>Authorize</c> rules: an approval's job, an execution (a deleted one keeps its id and an
    /// unknown queue), or a job type or recurring job by name. Null for an entry about no single job (a bulk replay call).
    /// </summary>
    public async Task<JobTarget?> TargetAsync(AuditEntry entry)
    {
        if (entry.Target is not { } target)
        {
            return null;
        }

        if (entry.Action is "approve" or "reject" && long.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var approvalId)
            && await approvals.GetAsync(approvalId) is { } approval)
        {
            return await TargetAsync(approval);
        }

        if (JobId.TryParse(target, out var jobId))
        {
            return await TargetAsync(jobId);
        }

        return await TargetAsync(target);
    }

    public async Task RetryAsync(JobId jobId) => await ActAsync(CronlynAction.Retry, await TargetAsync(jobId), "retry", () => scheduler.RetryAsync(jobId));

    public async Task CancelAsync(JobId jobId) => await ActAsync(CronlynAction.Cancel, await TargetAsync(jobId), "cancel", () => scheduler.CancelAsync(jobId));

    public async Task DeleteAsync(JobId jobId) => await ActAsync(CronlynAction.Delete, await TargetAsync(jobId), "delete", () => scheduler.DeleteAsync(jobId));

    public async Task TriggerAsync(string name) => await ActAsync(CronlynAction.Trigger, await TargetAsync(name), "trigger", () => scheduler.TriggerRecurringAsync(name));

    public async Task PauseAsync(string name) => await ActAsync(CronlynAction.Pause, await TargetAsync(name), "pause", () => scheduler.PauseRecurringAsync(name));

    public async Task ResumeAsync(string name) => await ActAsync(CronlynAction.Resume, await TargetAsync(name), "resume", () => scheduler.ResumeRecurringAsync(name));

    public async Task ChangeScheduleAsync(string name, string cron, string? timeZone)
        => await ActAsync(CronlynAction.ChangeSchedule, await TargetAsync(name), "update-schedule", () => scheduler.UpdateRecurringAsync(name, cron, timeZone));

    /// <summary>"Retry all": replays every dead-lettered job that matches the filter and that the rules let the user retry; returns how many.</summary>
    public async Task<int> RetryManyAsync(RetryFilter filter)
    {
        var count = 0;
        await ActAsync(CronlynAction.Retry, null, "retry", async () =>
        {
            if (!HasRules)
            {
                count = await scheduler.RetryManyAsync(filter);
                return;
            }

            foreach (var id in await RetryableAsync(filter, await AccessAsync()))
            {
                try
                {
                    await scheduler.RetryAsync(id);
                    count++;
                }
                catch (InvalidOperationException)
                {
                    // Replayed or deleted by someone else since the query.
                }
            }
        });
        return count;
    }

    /// <summary>How many jobs "Retry all" would replay for this user: a count of the jobs the rules hide would reveal them.</summary>
    public async Task<long> CountRetryableAsync(RetryFilter filter)
        => HasRules
            ? (await RetryableAsync(filter, await AccessAsync())).Count
            : await storage.CountJobsAsync(Query(filter));

    // ponytail: with rules, every matching dead-lettered job is read to check them; filter in storage if dead letters pile up.
    private async Task<List<JobId>> RetryableAsync(RetryFilter filter, (ClaimsPrincipal User, CronlynPermissions Permissions) access)
    {
        var allowed = new List<JobId>();
        string? cursor = null;
        do
        {
            var page = await storage.QueryJobsAsync(Query(filter) with { Cursor = cursor, Limit = 500 });
            allowed.AddRange(page.Items.Where(j => Allows(access, CronlynAction.Retry, JobTargets.Of(j))).Select(j => j.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return allowed;
    }

    private static JobQuery Query(RetryFilter filter) => new()
    {
        JobName = filter.JobName, Queue = filter.Queue, States = [JobState.DeadLettered],
        CreatedAtOrAfter = filter.CreatedAtOrAfter, CreatedBefore = filter.CreatedBefore, OldestFirst = true,
    };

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

    private async Task<ClaimsPrincipal> UserAsync() => (await authenticationState.GetAuthenticationStateAsync()).User;

    private async Task<JobTarget> TargetAsync(JobId jobId)
        => await storage.GetJobAsync(jobId) is { } job ? JobTargets.Of(job) : new JobTarget(jobId.ToString(), null, jobId);

    /// <summary>Runs <paramref name="act"/> as the operator, or refuses it: <paramref name="target"/> null checks the permission only.</summary>
    private async Task ActAsync(CronlynAction action, JobTarget? target, string auditAction, Func<Task> act)
    {
        var access = await AccessAsync();
        (actor.Name, actor.Source, actor.User) = (access.User.Identity?.Name ?? "local", Source, access.User);
        var permission = CronlynAuthorization.RequiredPermission(action);
        if (!access.Permissions.HasFlag(permission) || (target is not null && !authorization.RulesAllow(access.User, action, target)))
        {
            var message = access.Permissions.HasFlag(permission)
                ? $"An Authorize rule refuses '{auditAction}' on '{target!.Name}' for this user."
                : $"'{auditAction}' needs the permission '{CronlynAuthorization.Name(permission)}', which this user does not have.";
            await storage.AppendAuditAsync(new AuditEntry
            {
                Timestamp = clock.GetUtcNow(),
                Actor = actor.Name,
                Source = Source,
                Action = auditAction,
                Target = target?.Id?.ToString() ?? target?.Name,
                Result = message,
                Succeeded = false,
            });
            throw new UnauthorizedAccessException(message);
        }

        await act();
    }
}
