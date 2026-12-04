using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace Cronlyn.Dashboard;

// BL0013: the authentication state is read again on every call, never cached, so it cannot go stale.
#pragma warning disable BL0013

/// <summary>
/// Every action that changes a job goes through here, in the circuit's scope. It is refused unless the user meets
/// <see cref="CronlynDashboardOptions.AdminPolicy"/> (or no policy is configured: local requests only), whatever the UI shows.
/// The scheduler records each action in the audit log with <see cref="CronlynActor"/>, set here to the operator.
/// Approval decisions are not job changes: <see cref="ApprovalService"/> allows them to users in the request's approver role only.
/// </summary>
internal sealed class DashboardActions(
    IJobScheduler scheduler,
    CronlynActor actor,
    AuthenticationStateProvider authenticationState,
    IAuthorizationService authorization,
    CronlynDashboardOptions options,
    ApprovalService approvals)
{
    public const string Source = "dashboard";

    public async Task<bool> CanChangeJobsAsync()
    {
        if (options.AdminPolicy is null)
        {
            // Only a viewer policy: read-only for everyone. No policy at all: local requests only, which can do everything.
            return options.ViewerPolicy is null;
        }

        var state = await authenticationState.GetAuthenticationStateAsync();
        return (await authorization.AuthorizeAsync(state.User, options.AdminPolicy)).Succeeded;
    }

    public Task RetryAsync(JobId jobId) => RunAsync(() => scheduler.RetryAsync(jobId));

    /// <summary>"Retry all": replays every dead-lettered job that matches the filter; returns how many.</summary>
    public async Task<int> RetryManyAsync(RetryFilter filter)
    {
        var count = 0;
        await RunAsync(async () => count = await scheduler.RetryManyAsync(filter));
        return count;
    }

    public Task CancelAsync(JobId jobId) => RunAsync(() => scheduler.CancelAsync(jobId));

    public Task DeleteAsync(JobId jobId) => RunAsync(() => scheduler.DeleteAsync(jobId));

    public Task TriggerAsync(string name) => RunAsync(() => scheduler.TriggerRecurringAsync(name));

    public Task PauseAsync(string name) => RunAsync(() => scheduler.PauseRecurringAsync(name));

    public Task ResumeAsync(string name) => RunAsync(() => scheduler.ResumeRecurringAsync(name));

    public Task ChangeScheduleAsync(string name, string cron, string? timeZone) => RunAsync(() => scheduler.UpdateRecurringAsync(name, cron, timeZone));

    /// <summary>Whether the user may decide <paramref name="request"/>: the same rule <see cref="ApprovalService"/> enforces.</summary>
    public async Task<bool> CanDecideAsync(ApprovalRequest request)
    {
        var user = await UserAsync();
        return user.Identity?.IsAuthenticated == true && user.IsInRole(request.ApproverRole);
    }

    /// <summary>Refused with <see cref="CronlynErrorCodes.ApprovalForbidden"/> for a user outside the request's approver role.</summary>
    public Task<ApprovalRequest> ApproveAsync(long id, string? comment) => DecideAsync((user, ct) => approvals.ApproveAsync(id, user, comment, ct));

    public Task<ApprovalRequest> RejectAsync(long id, string? comment) => DecideAsync((user, ct) => approvals.RejectAsync(id, user, comment, ct));

    private async Task<ApprovalRequest> DecideAsync(Func<ClaimsPrincipal, CancellationToken, Task<ApprovalRequest>> decide)
    {
        var user = await UserAsync();
        actor.Name = user.Identity?.Name ?? "anonymous";
        actor.Source = Source;
        return await decide(user, CancellationToken.None);
    }

    private async Task<ClaimsPrincipal> UserAsync() => (await authenticationState.GetAuthenticationStateAsync()).User;

    private async Task RunAsync(Func<Task> action)
    {
        if (!await CanChangeJobsAsync())
        {
            throw new UnauthorizedAccessException("Changing jobs from the dashboard requires its AdminPolicy.");
        }

        actor.Name = (await UserAsync()).Identity?.Name ?? "local";
        actor.Source = Source;
        await action();
    }
}
