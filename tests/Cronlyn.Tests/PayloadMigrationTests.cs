namespace Cronlyn.Tests;

/// <summary>docs/jobs.md "Payload versioning". Random migration graphs: Cronlyn.Properties/PayloadMigrationProperties.cs.</summary>
public class PayloadMigrationTests
{
    [Fact]
    public async Task Migrations_apply_in_order_up_to_the_current_version()
    {
        var job = await Versioned.RunAsync(1, 3, (2, 3), (1, 2));
        job.State.ShouldBe(JobState.Succeeded);
        job.Result.ShouldBe("""{"path":["1-2","2-3"]}""");
    }

    /// <summary>Counterexample from PayloadMigrationProperties: the engine followed the first migration registered from each version and gave up at a dead end.</summary>
    [Fact]
    public async Task A_dead_end_does_not_hide_another_path()
    {
        var job = await Versioned.RunAsync(1, 3, (1, 2), (1, 3));
        job.State.ShouldBe(JobState.Succeeded);
        job.Result.ShouldBe("""{"path":["1-3"]}""");
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(4, 3)]
    public async Task Without_a_path_the_job_is_dead_lettered_without_retries(int stored, int current)
    {
        var job = await Versioned.RunAsync(stored, current, (1, 2), (2, 4));
        (job.State, job.ErrorCode, job.Attempt).ShouldBe((JobState.DeadLettered, CronlynErrorCodes.PayloadNoMigration, 1));
    }
}
