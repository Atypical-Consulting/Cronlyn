using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Properties;

/// <summary>docs/scheduling.md "Misfires": how many catch-up runs each policy creates after downtime.</summary>
public class MisfireProperties
{
    [Fact]
    public async Task Each_misfire_policy_creates_the_documented_number_of_catch_up_runs()
    {
        var cases = Gen.Select(Gen.OneOf(MisfirePolicy.Skip, MisfirePolicy.RunOnce, MisfirePolicy.RunAll), Gen.Int[1, 59], Gen.Int[0, 6], Gen.Int[0, 59], Gen.Int[0, 59]);
        foreach (var (policy, startMinute, downHours, downMinutes, downSeconds) in cases.Array[25].Single())
        {
            var start = new DateTimeOffset(2026, 12, 4, 10, startMinute, 0, TimeSpan.Zero);
            await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddHourlyJob(job => job.RunOn("0 * * * *").Misfire = policy), now: start);
            await host.RunUntilDoneAsync(maxClockMoves: 0);

            // The node is down, then finds the clock moved on.
            var now = start + new TimeSpan(downHours, downMinutes, downSeconds);
            host.Clock.SetUtcNow(now);
            await host.RunUntilDoneAsync(maxClockMoves: 0);

            var due = Enumerable.Range(1, 8).Select(h => new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero).AddHours(h)).Where(o => o > start && o <= now).ToList();
            var late = due.Count(o => o < now - TimeSpan.FromMinutes(1));
            var onTime = due.Count - late;
            var expected = policy switch
            {
                MisfirePolicy.Skip => onTime,
                MisfirePolicy.RunOnce => onTime > 0 ? onTime : Math.Min(late, 1),
                _ => due.Count,
            };

            var runs = await host.Storage.QueryJobsAsync(new JobQuery { JobName = "hourly", Limit = 100 });
            runs.Items.Count.ShouldBe(expected, $"{policy}, {start:HH:mm} -> {now:HH:mm:ss}");
            runs.Items.ShouldAllBe(j => j.State == JobState.Succeeded);
            runs.Items.Select(j => j.OccurrenceKey).Distinct().Count().ShouldBe(expected);
            var recurring = (await host.Storage.GetRecurringJobAsync("hourly"))!;
            if (due.Count > 0)
            {
                recurring.LastOccurrence.ShouldBe(due[^1]);
            }
        }
    }
}
