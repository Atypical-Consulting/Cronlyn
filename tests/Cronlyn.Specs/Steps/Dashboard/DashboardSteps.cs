namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>DASH work package: Dashboard. Add more files in this folder as needed. See STEPS.md.</summary>
[Binding]
public sealed class DashboardSteps(CronlynTestContext context)
{
    public CronlynTestContext Context { get; } = context;
}
