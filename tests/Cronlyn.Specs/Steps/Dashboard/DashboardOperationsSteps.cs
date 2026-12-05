namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>DashboardOperationsPages.feature: the Queues page, the Workers page and the worker sheet.</summary>
[Binding]
public sealed class DashboardOperationsSteps(CronlynTestContext context, DashboardDriver dashboard)
{
    internal CronlynTestContext Context => context;

    internal DashboardDriver Dashboard => dashboard;
}
