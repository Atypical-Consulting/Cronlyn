using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Web;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;

namespace Cronlyn.Dashboard.Internal;

/// <summary>
/// A dashboard page: loads its data from storage, then reloads it every second once interactive, so a job that starts,
/// succeeds or fails shows up without a page reload. Works the same when the dashboard runs in another app than the workers.
/// Its filters live in the query string, so a filtered page is a link that can be shared; it reloads when the address changes.
/// </summary>
/// <remarks>ponytail: one storage poll per open page per second; push from engine notifications if that load ever matters.</remarks>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
[SuppressMessage("Design", "CA1063:Implement IDisposable Correctly", Justification = "A Blazor component with no unmanaged state; Dispose(bool) would add public API for no finalizer.")]
[SuppressMessage("Usage", "CA1816:Dispose methods should call SuppressFinalize", Justification = "No finalizer here or in the dashboard pages that derive from it.")]
public abstract class LivePage : ComponentBase, IDisposable
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

    private ITimer? _timer;
    private int _refreshing;
    private bool _listening;
    private bool _reloading;

    [Inject] internal TimeProvider Time { get; set; } = default!;

    [Inject] internal DashboardActions Actions { get; set; } = default!;

    [Inject] internal NavigationManager Navigator { get; set; } = default!;

    [Inject] internal SecretRedactor ErrorRedactor { get; set; } = default!;

    [Inject] internal DaisyBlazor.ISnackbar Toasts { get; set; } = default!;

    /// <summary>False without <c>jobs:write</c>: every action that changes a job is hidden (and refused by <see cref="DashboardActions"/>).</summary>
    protected bool CanChange => _access.Permissions.HasFlag(CronlynPermissions.JobsWrite);

    private (System.Security.Claims.ClaimsPrincipal User, CronlynPermissions Permissions) _access = (new(), CronlynPermissions.None);

    /// <summary>The current user's permissions, read again before every load.</summary>
    private protected CronlynPermissions Permissions => _access.Permissions;

    /// <summary>Whether the user may do <paramref name="action"/> on <paramref name="job"/> (permission and <c>Authorize</c> rules): shows or hides a control.</summary>
    private protected bool Can(CronlynAction action, JobTarget job) => Actions.Allows(_access, action, job);

    /// <summary>Whether the user may see <paramref name="job"/> (its tenant included, as the API and MCP check it); the pages leave the others out.</summary>
    private protected bool CanSee(JobExecution job) => Can(CronlynAction.Read, JobTargets.Of(job));

    /// <summary>The message of the last action that failed.</summary>
    protected string? Error { get; private set; }

    /// <summary>Loads the page's data from storage; called on each parameter change, address change, action and refresh.</summary>
    protected abstract Task LoadAsync();

    /// <summary>Starts following address changes, reads whether the user can change jobs, and loads the data.</summary>
    protected override async Task OnParametersSetAsync()
    {
        if (!_listening)
        {
            Navigator.LocationChanged += OnLocationChanged;
            _listening = true;
        }

        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        _access = await Actions.AccessAsync();
        if (Actions.SignedOut)
        {
            // The user is no longer valid: a full reload sends a new request, which the app authenticates (or challenges) again.
            if (!_reloading)
            {
                _reloading = true;
                Navigator.NavigateTo(Navigator.Uri, forceLoad: true);
            }

            return;
        }

        Now = Time.GetUtcNow();
        await LoadAsync();
    }

    /// <summary>On the first interactive render, starts reloading the data every second.</summary>
    protected override void OnAfterRender(bool firstRender)
    {
        // Only once interactive: a prerendered page has no circuit to push to.
        if (firstRender)
        {
            _timer = Time.CreateTimer(_ => _ = InvokeAsync(RefreshAsync), null, RefreshInterval, RefreshInterval);
        }
    }

    /// <summary>A value of the page's query string, or null when it is absent or empty.</summary>
    private protected string? Query(string key)
        => HttpUtility.ParseQueryString(new Uri(Navigator.Uri).Query)[key] is { Length: > 0 } value ? value : null;

    /// <summary>Every non-empty value of a repeatable query string key (<c>?tag=a&amp;tag=b</c>), in the order of the address.</summary>
    private protected string[] QueryValues(string key)
        => [.. (HttpUtility.ParseQueryString(new Uri(Navigator.Uri).Query).GetValues(key) ?? []).Where(v => v.Length > 0)];

    /// <summary>An instant of the query string: ISO 8601, or a <c>datetime-local</c> value read as UTC.</summary>
    private protected DateTimeOffset? QueryTime(string key)
        => DateTimeOffset.TryParse(Query(key), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    /// <summary>Goes to this page with these query values (null or empty removes one); the page reloads.</summary>
    private protected void NavigateToQuery(IReadOnlyDictionary<string, object?> values)
        => Navigator.NavigateTo(Navigator.GetUriWithQueryParameters(values.ToDictionary(v => v.Key, v => v.Value is "" ? null : v.Value, StringComparer.Ordinal)));

    /// <summary>This page's address with one query value changed, for links such as the next page.</summary>
    private protected string UriWithQuery(string key, string? value) => Navigator.GetUriWithQueryParameter(key, value);

    private void OnLocationChanged(object? sender, LocationChangedEventArgs e) => _ = InvokeAsync(async () =>
    {
        await ReloadAsync();
        StateHasChanged();
    });

    private async Task RefreshAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1)
        {
            return;
        }

        try
        {
            await ReloadAsync();
            StateHasChanged();
        }
        finally
        {
            _refreshing = 0;
        }
    }

    /// <summary>Runs an action, shows its error if it fails, and reloads.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Whatever the action throws is shown to the operator on the page, redacted.")]
    private protected async Task RunAsync(Func<DashboardActions, Task> action)
    {
        Error = null;
        try
        {
            await action(Actions);
        }
        catch (Exception exception)
        {
            Error = ErrorRedactor.Redact(exception.Message);
        }

        await ReloadAsync();
    }

    /// <summary>
    /// The toast: says what an action did, for 6 seconds, and offers its real inverse action when there is one (never an undo). The inverse
    /// says what it did in a toast of its own, or its error, redacted.
    /// </summary>
    private protected void ShowToast(string message, (string Action, Func<Task> Inverse, string Done)? inverse = null)
        => ShowToast(message, inverse is var (action, act, done) ? (action, () => InverseThenAsync(act, done)) : null);

    private static async Task<string> InverseThenAsync(Func<Task> inverse, string done)
    {
        await inverse();
        return done;
    }

    /// <summary>The toast, whose inverse action returns what it did (a count it only knows once done), shown in a toast of its own.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Whatever the inverse action throws is shown to the operator in a toast, redacted.")]
    private protected void ShowToast(string message, (string Action, Func<Task<string>> Inverse)? inverse) => Toasts.Add(message, DaisyBlazor.Severity.Normal, o =>
    {
        if (inverse is var (action, act))
        {
            o.Action = action;
            o.OnAction = async () =>
            {
                try
                {
                    Toasts.Add(await act(), DaisyBlazor.Severity.Normal, Quiet);
                }
                catch (Exception exception)
                {
                    Toasts.Add(ErrorRedactor.Redact(exception.Message), DaisyBlazor.Severity.Error, Quiet);
                }
            };
        }

        Quiet(o);
    });

    private static void Quiet(DaisyBlazor.SnackbarOptions o)
    {
        o.VisibleStateDuration = 6000;
        o.HideIcon = true;
        o.ShowCloseIcon = false;
    }

    /// <summary>Stops the refresh timer and stops following address changes.</summary>
    public void Dispose()
    {
        Disposed = true;
        _timer?.Dispose();
        if (_listening)
        {
            Navigator.LocationChanged -= OnLocationChanged;
        }
    }

    /// <summary>True once the page is closed (the operator left it, or the circuit ended): a long action stops at its next step.</summary>
    private protected bool Disposed { get; private set; }

    /// <summary>The time of the last load: relative times and running durations are measured from it.</summary>
    private protected DateTimeOffset Now { get; private set; }
}
