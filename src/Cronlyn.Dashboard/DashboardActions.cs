using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;

namespace Cronlyn.Dashboard;

// BL0013: the authentication state is read again on every call, never cached, so it cannot go stale.
#pragma warning disable BL0013

/// <summary>
/// Every action that changes a job goes through here, in the circuit's scope. It is refused unless the user meets
/// <see cref="CronlynDashboardOptions.AdminPolicy"/> (or no policy is configured: local requests only), whatever the UI shows.
/// The scheduler records each action in the audit log with <see cref="CronlynActor"/>, set here to the operator.
/// </summary>
internal sealed class DashboardActions(
    IJobScheduler scheduler,
    CronlynActor actor,
    AuthenticationStateProvider authenticationState,
    IAuthorizationService authorization,
    CronlynDashboardOptions options)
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

    public Task CancelAsync(JobId jobId) => RunAsync(() => scheduler.CancelAsync(jobId));

    public Task DeleteAsync(JobId jobId) => RunAsync(() => scheduler.DeleteAsync(jobId));

    public Task TriggerAsync(string name) => RunAsync(() => scheduler.TriggerRecurringAsync(name));

    public Task PauseAsync(string name) => RunAsync(() => scheduler.PauseRecurringAsync(name));

    public Task ResumeAsync(string name) => RunAsync(() => scheduler.ResumeRecurringAsync(name));

    public Task ChangeScheduleAsync(string name, string cron, string? timeZone) => RunAsync(() => scheduler.UpdateRecurringAsync(name, cron, timeZone));

    private async Task RunAsync(Func<Task> action)
    {
        if (!await CanChangeJobsAsync())
        {
            throw new UnauthorizedAccessException("Changing jobs from the dashboard requires its AdminPolicy.");
        }

        var state = await authenticationState.GetAuthenticationStateAsync();
        actor.Name = state.User.Identity?.Name ?? "local";
        actor.Source = Source;
        await action();
    }
}
