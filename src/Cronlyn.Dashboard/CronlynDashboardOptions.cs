namespace Cronlyn.Dashboard;

/// <summary>Dashboard authorization. With no policy, only requests from the local machine are answered.</summary>
public sealed class CronlynDashboardOptions
{
    /// <summary>Users who meet it can do everything: see, retry, cancel, delete, trigger, pause, resume, change schedules.</summary>
    public string? AdminPolicy { get; set; }

    /// <summary>Users who meet it get read-only access; every action that changes a job is hidden and refused by the server.</summary>
    public string? ViewerPolicy { get; set; }

    /// <summary>The path the dashboard is mapped at, set by <c>MapCronlynDashboard</c>.</summary>
    internal string Path { get; set; } = "/cronlyn";

    internal bool HasPolicy => AdminPolicy is not null || ViewerPolicy is not null;
}
