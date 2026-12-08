namespace Cronlyn.Specs.Steps.Core;

/// <summary>JobRetention.feature: finished executions seeded in the shared in-memory storage, then the daily cleanup under the scenario's FakeTimeProvider.</summary>
[Binding]
[Scope(Feature = "Retention per job type")]
public sealed class JobRetentionSteps(CronlynTestContext context)
{
    private readonly Dictionary<string, JobId> _executions = [];

    [Given(@"^""([^""]+)"" keeps its finished executions for (\d+) days$")]
    public void GivenKeepsItsFinishedExecutionsFor(string job, int days)
        => context.RegisterJob(job, j => j.Retention = TimeSpan.FromDays(days));

    [Given(@"^""([^""]+)"" and ""([^""]+)"" each succeeded on (\S+)$")]
    public async Task GivenEachSucceeded(string first, string second, string time)
    {
        await SeedAsync(first, JobState.Succeeded, time);
        await SeedAsync(second, JobState.Succeeded, time);
    }

    [Given(@"^""([^""]+)"" succeeded on (\S+)$")]
    public Task GivenSucceeded(string job, string time) => SeedAsync(job, JobState.Succeeded, time);

    [Given(@"^""([^""]+)"" was dead-lettered on (\S+)$")]
    public Task GivenDeadLettered(string job, string time) => SeedAsync(job, JobState.DeadLettered, time);

    [When(@"^the clock reaches (\S+) and the daily cleanup runs$")]
    public Task WhenTheClockReaches(string time) => context.AdvanceToAsync(CronlynTestContext.ParseTime(time));

    // Scoped, so it wins over the dashboard's step: the start is the engine's, and its exception is the scenario's outcome.
    [When(@"^the app starts$")]
    public async Task WhenTheAppStarts()
    {
        try
        {
            await context.EnsureStartedAsync();
        }
        catch (InvalidOperationException exception)
        {
            context.LastException = exception;
        }
    }

    [Then(@"^the execution of ""([^""]+)"" is deleted$")]
    public async Task ThenDeleted(string job) => (await context.JobStorage.GetJobAsync(_executions[job])).ShouldBeNull($"The execution of '{job}' was not deleted.");

    [Then(@"^the execution of ""([^""]+)"" is kept$")]
    public async Task ThenKept(string job) => (await context.JobStorage.GetJobAsync(_executions[job])).ShouldNotBeNull($"The execution of '{job}' was deleted.");

    /// <summary>The clock starts at the first execution's time, so that the scenario's "clock reaches" only ever moves forward.</summary>
    private async Task SeedAsync(string job, JobState state, string time)
    {
        var at = CronlynTestContext.ParseTime(time);
        context.EnsureJobRegistered(job);
        if (at < context.Clock.GetUtcNow())
        {
            context.SetCurrentTime(at);
        }

        _executions[job] = await Storage.StorageSteps.SeedFinishedAsync(context.SharedInMemoryStorage, state, at, job);
    }
}
