namespace Cronlyn.Specs.Steps.Shared;

/// <summary>Shared: starting the scheduler and simulated nodes. See STEPS.md.</summary>
[Binding]
public sealed class NodeSteps(CronlynTestContext context)
{
    [Given(@"^the scheduler is running$")]
    public void GivenTheSchedulerIsRunning() => context.ClientMode = false;

    /// <summary>Declarative: the nodes start on the first step that needs them, after the remaining Givens registered their jobs.</summary>
    [Given(@"^(\d+) nodes are running$")]
    public void GivenNodesAreRunning(int count) => context.NodeCount = count;
}
