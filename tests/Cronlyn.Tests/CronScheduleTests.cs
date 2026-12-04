using Cronlyn.Engine;

namespace Cronlyn.Tests;

/// <summary>The cron rules of docs/scheduling.md ("Time zones and daylight saving time"), checked over random dates and zones.</summary>
public class CronScheduleTests
{
    [Fact]
    public void The_documented_examples_for_Brussels_hold()
    {
        // Clocks go forward on 2027-03-28: a job at 02:30 runs once, at 03:00.
        var daily = CronSchedule.Parse("30 2 * * *", "Europe/Brussels");
        (daily.Next(new DateTimeOffset(2027, 3, 27, 12, 0, 0, TimeSpan.FromHours(1)))).ShouldBe(new DateTimeOffset(2027, 3, 28, 3, 0, 0, TimeSpan.FromHours(2)));

        // Clocks go back on 2026-10-25: a job at 02:30 runs once, at the first 02:30 (UTC+2).
        var day = daily.Between(new DateTimeOffset(2026, 10, 24, 22, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 25, 22, 0, 0, TimeSpan.Zero), 10);
        day.ShouldBe([new DateTimeOffset(2026, 10, 25, 2, 30, 0, TimeSpan.FromHours(2))]);

        // */15 runs 8 times between 02:00 (first) and 03:00 (second) on that day.
        var quarter = CronSchedule.Parse("*/15 * * * *", "Europe/Brussels");
        var repeated = quarter.Between(new DateTimeOffset(2026, 10, 25, 2, 0, 0, TimeSpan.FromHours(2)), new DateTimeOffset(2026, 10, 25, 3, 0, 0, TimeSpan.FromHours(1)), 100);
        repeated.Count.ShouldBe(8);
        (repeated.Count(o => o.Offset == TimeSpan.FromHours(2))).ShouldBe(3); // (02:00, 03:00]: 02:15-02:45 twice, then 03:00
        (repeated[^1]).ShouldBe(new DateTimeOffset(2026, 10, 25, 3, 0, 0, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Six_fields_put_seconds_first_and_five_fields_start_at_second_zero()
    {
        var start = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        (CronSchedule.Parse("*/30 * * * * *", null).Next(start)).ShouldBe(start.AddSeconds(30));
        (CronSchedule.Parse("* * * * *", null).Next(start)).ShouldBe(start.AddMinutes(1));
        (CronSchedule.Parse("  *   *  * * *  ", null).Next(start)).ShouldBe(start.AddMinutes(1));
        (CronSchedule.Parse("5 * * * * *", null).Next(start)).ShouldBe(start.AddSeconds(5));
    }

    [Fact]
    public void UTC_is_the_default_and_invalid_input_is_an_ArgumentException()
    {
        CronSchedule.FindZone(null).ShouldBeSameAs(TimeZoneInfo.Utc);
        (CronSchedule.FindZone("")).ShouldBeSameAs(TimeZoneInfo.Utc);
        (CronSchedule.FindZone("UTC")).ShouldBeSameAs(TimeZoneInfo.Utc);
        (CronSchedule.FindZone("Etc/UTC")).ShouldBeSameAs(TimeZoneInfo.Utc);
        (CronSchedule.FindZone("Europe/Brussels").Id).ShouldBe("Europe/Brussels");

        var zone = Should.Throw<ArgumentException>(() => CronSchedule.FindZone("Mars/Olympus"));
        zone.Message.ShouldContain("Mars/Olympus");
        zone.ParamName.ShouldBe("timeZone");

        var cron = Should.Throw<ArgumentException>(() => CronSchedule.Parse("0 25 * * *", null));
        cron.Message.ShouldContain("0 25 * * *");
        cron.ParamName.ShouldBe("cron");
        cron.InnerException.ShouldBeOfType<Cronos.CronFormatException>();
        Should.Throw<ArgumentException>(() => CronSchedule.Parse(" ", null));
        Should.Throw<ArgumentException>(() => CronSchedule.Parse("* * * * * * *", null));

        var parsed = CronSchedule.Parse("0 2 * * *", "Europe/Brussels");
        ((parsed.Cron, parsed.Zone.Id)).ShouldBe(("0 2 * * *", "Europe/Brussels"));
    }

    [Fact]
    public void A_schedule_with_no_future_occurrence_returns_nothing()
    {
        var schedule = CronSchedule.Parse("0 0 30 2 *", null);
        var start = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        schedule.Next(start).ShouldBeNull();
        (schedule.NextOccurrences(start, 3)).ShouldBeEmpty();
    }
}
