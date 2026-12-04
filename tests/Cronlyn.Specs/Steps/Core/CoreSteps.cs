namespace Cronlyn.Specs.Steps.Core;

/// <summary>CORE work package: Scheduling, ExecutionAndReliability, JobChaining (v1 scenarios), Observability, StructuredErrors, NaturalLanguageSchedules, JobDefinitionAndRegistration (DI, fake clock, payload versioning). Add more files in this folder as needed. See STEPS.md.</summary>
[Binding]
public sealed class CoreSteps(CronlynTestContext context)
{
    public CronlynTestContext Context { get; } = context;
}
