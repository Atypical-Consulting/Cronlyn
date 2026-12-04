namespace Cronlyn.Specs.Steps.AI;

/// <summary>AI work package: LLMJobs, FailureDiagnosis, BatchLLMProcessing (v2). Add more files in this folder as needed. See STEPS.md.</summary>
[Binding]
public sealed class AISteps(CronlynTestContext context)
{
    public CronlynTestContext Context { get; } = context;
}
