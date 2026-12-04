using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>docs/scheduling.md "Misfires": how many catch-up runs each policy creates after downtime.</summary>
public class MisfireTests
{
    [Theory]
    [InlineData(MisfirePolicy.Skip, 0)]
    [InlineData(MisfirePolicy.RunOnce, 1)]
    [InlineData(MisfirePolicy.RunAll, 3)]
    public async Task The_documented_example_from_10_05_to_13_05(MisfirePolicy policy, int runs)
    {
        var start = new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero);
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddHourlyJob(job => job.RunOn("0 * * * *").Misfire(policy)), now: start);
        await host.RunUntilDoneAsync(maxClockMoves: 0);
        host.Clock.SetUtcNow(start.AddHours(3));
        await host.RunUntilDoneAsync(maxClockMoves: 0);

        var jobs = (await host.Storage.QueryJobsAsync(new JobQuery { JobName = "hourly", Limit = 100 })).Items;
        jobs.Count.ShouldBe(runs);
        if (policy == MisfirePolicy.RunAll)
        {
            jobs.Select(j => j.OccurrenceKey).Order().ShouldBe(["hourly@2026-12-04T11:00:00.0000000Z", "hourly@2026-12-04T12:00:00.0000000Z", "hourly@2026-12-04T13:00:00.0000000Z"]);
        }
    }
}
