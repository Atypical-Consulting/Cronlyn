namespace Cronlyn.Specs.Steps.Shared;

/// <summary>Shared: compiling test sources with the Cronlyn generator and analyzers. See STEPS.md.</summary>
[Binding]
public sealed class CompilationSteps(CronlynTestContext context)
{
    [When(@"^the project is compiled$")]
    public async Task WhenTheProjectIsCompiled() => context.Compilation = await CompilationHarness.CompileAsync(context.Sources);
}
