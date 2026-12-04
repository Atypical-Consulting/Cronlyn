namespace Cronlyn.Specs.Steps.V2;

/// <summary>V2 work package: DurableWorkflows, JobChaining (v2 fan-out/fan-in), ProjectScaffolding. Add more files in this folder as needed. See STEPS.md.</summary>
[Binding]
public sealed class V2Steps(CronlynTestContext context)
{
    public CronlynTestContext Context { get; } = context;
}
