namespace Cronlyn.Specs.Steps.Docs;

/// <summary>DOCS work package: AIReadableDocumentation. Add more files in this folder as needed. See STEPS.md.</summary>
[Binding]
public sealed class DocsSteps(CronlynTestContext context)
{
    public CronlynTestContext Context { get; } = context;
}
