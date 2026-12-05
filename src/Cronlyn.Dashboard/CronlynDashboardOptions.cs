namespace Cronlyn.Dashboard;

/// <summary>Where the dashboard is mapped. Who may use it comes from <c>cronlyn.AddSecurity(...)</c>.</summary>
internal sealed class CronlynDashboardOptions
{
    /// <summary>The path the dashboard is mapped at, set by <c>MapCronlynDashboard</c>.</summary>
    public string Path { get; set; } = "/cronlyn";
}
