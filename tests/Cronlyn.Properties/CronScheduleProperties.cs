using Cronlyn.Engine;

namespace Cronlyn.Properties;

/// <summary>The cron rules of docs/scheduling.md ("Time zones and daylight saving time"), checked over random dates and zones.</summary>
public class CronScheduleProperties
{
    private static readonly string[] Zones = ["Europe/Brussels", "America/New_York", "Australia/Sydney", "UTC"];

    /// <summary>An instant between 2026 and 2031, on the minute.</summary>
    private static readonly Gen<DateTimeOffset> Instants = Gen.Long[0, 5L * 365 * 24 * 60]
        .Select(minutes => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minutes));

    /// <summary>An instant within two days of a daylight saving time change in Europe or the US (March, October, November).</summary>
    private static readonly Gen<DateTimeOffset> NearDstChange =
        Gen.Select(Gen.Int[2026, 2030], Gen.OneOf(3, 10, 11), Gen.Int[0, 14 * 24 * 60],
            (year, month, minutes) => new DateTimeOffset(year, month, month == 11 ? 1 : 24, 0, 0, 0, TimeSpan.Zero).AddMinutes(minutes));

    [Fact]
    public void A_fixed_time_runs_once_per_local_day_at_that_time_or_the_first_valid_time_after_it() =>
        Gen.Select(Gen.Int[0, 59], Gen.Int[0, 23], Gen.OneOf(Zones), Gen.Frequency((1, Instants), (3, NearDstChange)))
            .Sample((minute, hour, zoneId, after) =>
            {
                var schedule = CronSchedule.Parse($"{minute} {hour} * * *", zoneId);
                var occurrences = schedule.Between(after, after.AddDays(20), 100);

                occurrences.Count.ShouldBeInRange(19, 21);
                var dates = occurrences.Select(o => DateOnly.FromDateTime(o.DateTime)).ToList();
                dates.Distinct().Count().ShouldBe(dates.Count);
                foreach (var pair in dates.Zip(dates.Skip(1))) { pair.Second.ShouldBe(pair.First.AddDays(1)); }

                foreach (var occurrence in occurrences)
                {
                    occurrence.Offset.ShouldBe(schedule.Zone.GetUtcOffset(occurrence));
                    var wanted = occurrence.Date + new TimeSpan(hour, minute, 0);
                    var expected = wanted;
                    while (schedule.Zone.IsInvalidTime(expected))
                    {
                        expected = expected.AddMinutes(1);
                    }

                    occurrence.DateTime.ShouldBe(expected);
                    if (schedule.Zone.IsAmbiguousTime(wanted))
                    {
                        // Clocks go back: the first of the two times, that is the earlier (summer) offset.
                        occurrence.Offset.ShouldBe(schedule.Zone.GetAmbiguousTimeOffsets(wanted).Max());
                    }
                }
            });

    [Fact]
    public void An_interval_schedule_runs_on_elapsed_time_across_clock_changes() =>
        Gen.Select(Gen.OneOf(1, 5, 10, 15, 20, 30), Gen.OneOf("Europe/Brussels", "America/New_York"), NearDstChange)
            .Sample((step, zoneId, after) =>
            {
                var schedule = CronSchedule.Parse($"*/{step} * * * *", zoneId);
                var occurrences = schedule.Between(after, after.AddHours(30), 10_000);

                occurrences.Count.ShouldBe(30 * 60 / step);
                foreach (var pair in occurrences.Zip(occurrences.Skip(1))) { (pair.Second - pair.First).ShouldBe(TimeSpan.FromMinutes(step)); }
                foreach (var o in occurrences) { (o.Minute % step).ShouldBe(0); }
            });

    [Fact]
    public void Next_is_strictly_after_and_agrees_with_Between_and_NextOccurrences() =>
        Gen.Select(Gen.OneOf("0 2 * * *", "*/7 * * * *", "0 9 * * 1-5", "15 */3 * * *", "0 0 29 2 *", "*/30 * * * * *", "0 12 1,15 * *"),
                Gen.OneOf(Zones), Gen.Frequency((1, Instants), (2, NearDstChange)), Gen.Int[0, 59], Gen.Int[1, 8])
            .Sample((cron, zoneId, instant, second, count) =>
            {
                var after = instant.AddSeconds(second);
                var schedule = CronSchedule.Parse(cron, zoneId);
                var next = schedule.Next(after);
                next.ShouldNotBeNull();
                (next > after).ShouldBeTrue();
                next.Value.Offset.ShouldBe(schedule.Zone.GetUtcOffset(next.Value));
                schedule.Between(after, next.Value, 5).Single().ShouldBe(next.Value);
                (schedule.Between(after, next.Value.AddTicks(-1), 5)).ShouldBeEmpty();

                var list = schedule.NextOccurrences(after, count);
                list.Count.ShouldBe(count);
                list[0].ShouldBe(next.Value);
                foreach (var pair in list.Zip(list.Skip(1))) { pair.Second.ShouldBe(schedule.Next(pair.First)!.Value); }
                (schedule.Between(after, list[^1], count + 5)).ShouldBe(list);
                (schedule.Between(after, list[^1], count - 1)).ShouldBe(list.Take(count - 1));
            });

    /// <summary>A cron field over [lo, hi] and the values it allows: *, */k, a, a-b, a-b/k or a list.</summary>
    private static Gen<(string Text, HashSet<int> Values)> Field(int lo, int hi) => Gen.Frequency(
        (2, Gen.Const(("*", Enumerable.Range(lo, hi - lo + 1).ToHashSet()))),
        (2, Gen.Int[2, Math.Min(15, hi)].Select(k => ($"*/{k}", Enumerable.Range(lo, hi - lo + 1).Where(v => (v - lo) % k == 0).ToHashSet()))),
        (2, Gen.Int[lo, hi].Select(a => ($"{a}", new HashSet<int> { a }))),
        (2, Gen.Select(Gen.Int[lo, hi], Gen.Int[lo, hi], Gen.Int[1, 4], (a, b, k) => (Math.Min(a, b), Math.Max(a, b), k))
            .Select(r => (r.k == 1 ? $"{r.Item1}-{r.Item2}" : $"{r.Item1}-{r.Item2}/{r.k}", Enumerable.Range(r.Item1, r.Item2 - r.Item1 + 1).Where(v => (v - r.Item1) % r.k == 0).ToHashSet()))),
        (2, Gen.Int[lo, hi].Array[2, 4].Select(vs => (string.Join(",", vs), vs.ToHashSet()))));

    /// <summary>
    /// In UTC, the next occurrence is the first minute after the instant whose fields all match: a brute-force oracle, independent of Cronos.
    /// Day of month and day of week are never both restricted (their OR/AND rule is Cronos's to define); months are always *, so a match is never far.
    /// </summary>
    [Fact]
    public void In_UTC_the_next_occurrence_is_the_first_matching_minute() =>
        Gen.Select(Field(0, 59), Field(0, 23), Gen.Bool, Field(1, 31), Field(0, 6), Instants).Sample(c =>
        {
            var (minute, hour, byDay, dom, dow, after) = c;
            var (domText, domValues) = byDay ? dom : ("*", Enumerable.Range(1, 31).ToHashSet());
            var (dowText, dowValues) = byDay ? ("*", Enumerable.Range(0, 7).ToHashSet()) : dow;
            var cron = $"{minute.Text} {hour.Text} {domText} * {dowText}";

            var expected = after.AddMinutes(1);
            while (!(minute.Values.Contains(expected.Minute) && hour.Values.Contains(expected.Hour) && domValues.Contains(expected.Day) && dowValues.Contains((int)expected.DayOfWeek)))
            {
                expected = expected.AddMinutes(1);
            }

            CronSchedule.Parse(cron, "UTC").Next(after).ShouldBe(expected, cron);
        }, iter: 300);
}
