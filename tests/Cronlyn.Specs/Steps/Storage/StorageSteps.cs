namespace Cronlyn.Specs.Steps.Storage;

/// <summary>STORAGE work package: Persistence, MultiNodeCoordination. Add more files in this folder as needed. See STEPS.md.</summary>
[Binding]
public sealed class StorageSteps(CronlynTestContext context)
{
    public CronlynTestContext Context { get; } = context;
}
