namespace Cronlyn.Specs.Support;

[Binding]
public sealed class Hooks(CronlynTestContext context)
{
    [AfterScenario]
    public Task DisposeContextAsync() => context.DisposeAsync().AsTask();
}
