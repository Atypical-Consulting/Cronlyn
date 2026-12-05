namespace Cronlyn.Specs.Steps.Shared;

/// <summary>Shared: the fake clock. See STEPS.md.</summary>
[Binding]
public sealed class ClockSteps(CronlynTestContext context)
{
    [Given(@"^the current time is (\S+)$")]
    public void GivenTheCurrentTimeIs(string time) => context.SetCurrentTime(CronlynTestContext.ParseTime(time));

    [Given(@"^a FakeTimeProvider is registered in DI$")]
    public void GivenAFakeTimeProviderIsRegistered()
    {
        // Every test node registers context.Clock as its TimeProvider.
    }

    [Given(@"^the clock advances to (\S+)$")]
    [When(@"^the clock advances to (\S+)$")]
    public Task WhenTheClockAdvancesTo(string time) => context.AdvanceToAsync(CronlynTestContext.ParseTime(time));

    [When(@"^the clock advances by (\d+) (second|minute|hour|day)s?$")]
    public Task WhenTheClockAdvancesBy(int amount, string unit) => context.AdvanceAsync(CronlynTestContext.ParseDuration(amount, unit));

    [When(@"^the clock advances by (\d+) (second|minute|hour|day)s?, (\d+) (second|minute|hour|day)s? at a time$")]
    public async Task WhenTheClockAdvancesStepByStep(int amount, string unit, int stepAmount, string stepUnit)
    {
        var total = CronlynTestContext.ParseDuration(amount, unit);
        var step = CronlynTestContext.ParseDuration(stepAmount, stepUnit);
        for (var elapsed = TimeSpan.Zero; elapsed < total; elapsed += step)
        {
            await context.AdvanceAsync(step);
        }
    }
}
