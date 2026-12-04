using Microsoft.AspNetCore.Components;

namespace Cronlyn.Dashboard.Components;

/// <summary>
/// A dashboard page: loads its data from storage, then reloads it every second once interactive, so a job that starts,
/// succeeds or fails shows up without a page reload. Works the same when the dashboard runs in another app than the workers.
/// </summary>
/// <remarks>ponytail: one storage poll per open page per second; push from engine notifications if that load ever matters.</remarks>
public abstract class LivePage : ComponentBase, IDisposable
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

    private ITimer? _timer;
    private int _refreshing;

    [Inject] internal TimeProvider Time { get; set; } = default!;

    [Inject] internal DashboardActions Actions { get; set; } = default!;

    /// <summary>False for a viewer: every action that changes a job is hidden (and refused by <see cref="DashboardActions"/>).</summary>
    protected bool CanChange { get; private set; }

    /// <summary>The message of the last action that failed.</summary>
    protected string? Error { get; private set; }

    protected abstract Task LoadAsync();

    protected override async Task OnParametersSetAsync()
    {
        CanChange = await Actions.CanChangeJobsAsync();
        await LoadAsync();
    }

    protected override void OnAfterRender(bool firstRender)
    {
        // Only once interactive: a prerendered page has no circuit to push to.
        if (firstRender)
        {
            _timer = Time.CreateTimer(_ => _ = InvokeAsync(RefreshAsync), null, RefreshInterval, RefreshInterval);
        }
    }

    private async Task RefreshAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1)
        {
            return;
        }

        try
        {
            await LoadAsync();
            StateHasChanged();
        }
        finally
        {
            _refreshing = 0;
        }
    }

    /// <summary>Runs an action, shows its error if it fails, and reloads.</summary>
    private protected async Task RunAsync(Func<DashboardActions, Task> action)
    {
        Error = null;
        try
        {
            await action(Actions);
        }
        catch (Exception exception)
        {
            Error = exception.Message;
        }

        await LoadAsync();
    }

    public void Dispose() => _timer?.Dispose();
}
