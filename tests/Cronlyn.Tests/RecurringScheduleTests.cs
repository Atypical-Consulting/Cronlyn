using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>The schedule arithmetic and calendars of docs/design/scheduling.md: H, intervals across daylight saving time, postponement.</summary>
public class RecurringScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("sync-customer-42", "2026-12-05T04:57:00+00:00")]
    [InlineData("sync-customer-43", "2026-12-05T05:06:00+00:00")]
    public void H_spreads_recurring_jobs_by_their_name(string name, string next)
        => ScheduleMath.Next(name, new RecurringSchedule { Cron = "H H(0-5) * * *" }, Now).ShouldBe(DateTimeOffset.Parse(next, System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void A_whole_day_interval_keeps_the_wall_clock_time_across_daylight_saving_time()
    {
        var start = new DateTimeOffset(2027, 3, 20, 9, 0, 0, TimeSpan.FromHours(1));
        var schedule = new RecurringSchedule { Interval = TimeSpan.FromDays(14), StartAt = start, TimeZone = "Europe/Brussels" };

        var first = ScheduleMath.Next("report", schedule, start).ShouldNotBeNull();
        var second = ScheduleMath.Next("report", schedule, first).ShouldNotBeNull();

        (first, first.Offset).ShouldBe((new DateTimeOffset(2027, 4, 3, 9, 0, 0, TimeSpan.FromHours(2)), TimeSpan.FromHours(2)));
        (second, second.Offset).ShouldBe((new DateTimeOffset(2027, 4, 17, 9, 0, 0, TimeSpan.FromHours(2)), TimeSpan.FromHours(2)));
    }

    [Fact]
    public void A_sub_day_interval_counts_elapsed_time_when_clocks_go_back()
    {
        // 02:30 local happens twice on 2027-10-31 in Brussels: an hourly interval runs at both.
        var start = new DateTimeOffset(2027, 10, 31, 2, 30, 0, TimeSpan.FromHours(2));
        var schedule = new RecurringSchedule { Interval = TimeSpan.FromHours(1), StartAt = start, TimeZone = "Europe/Brussels" };

        var next = ScheduleMath.Next("poll", schedule, start).ShouldNotBeNull();

        (next - start).ShouldBe(TimeSpan.FromHours(1));
        (next.Hour, next.Minute, next.Offset).ShouldBe((2, 30, TimeSpan.FromHours(1)));
    }

    [Theory]
    [InlineData("2026-12-04T23:30:00+00:00", true)]
    [InlineData("2026-12-05T06:59:00+00:00", true)]
    [InlineData("2026-12-05T07:00:00+00:00", false)]
    [InlineData("2026-12-04T21:59:00+00:00", false)]
    public async Task A_daily_window_can_cross_midnight(string at, bool blocked)
    {
        var calendar = Calendar("quiet-hours", c => c.Between(new TimeOnly(22, 0), new TimeOnly(7, 0)));
        var set = new CalendarSet([], [calendar], TimeZoneInfo.Utc);

        (await Calendars.IsBlockedAsync(set, DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture), Cache(), default)).ShouldBe(blocked);
    }

    [Fact]
    public async Task A_postponed_execution_moves_to_the_end_of_the_window_in_the_calendar_time_zone()
    {
        var calendar = Calendar("quiet-hours", c => c.InTimeZone("Europe/Brussels").Between(new TimeOnly(22, 0), new TimeOnly(7, 0)));
        var set = new CalendarSet([], [calendar], TimeZoneInfo.Utc);

        var outcome = await Calendars.EvaluateAsync(set, new DateTimeOffset(2026, 12, 4, 21, 30, 0, TimeSpan.Zero), Cache(), default);

        outcome.ShouldBe(new CalendarOutcome(new DateTimeOffset(2026, 12, 5, 6, 0, 0, TimeSpan.Zero), PostponeReason: "22:00-07:00 in calendar 'quiet-hours'"));
    }

    [Fact]
    public async Task A_window_that_ends_in_a_daylight_saving_gap_postpones_to_the_first_valid_instant()
    {
        // 02:00-03:00 does not exist on 2027-03-28 in Brussels: the window ending at 02:30 ends at 03:00+02:00.
        var calendar = Calendar("maintenance", c => c.Between(new TimeOnly(0, 0), new TimeOnly(2, 30)));
        var set = new CalendarSet([], [calendar], CronSchedule.FindZone("Europe/Brussels"));

        var outcome = await Calendars.EvaluateAsync(set, new DateTimeOffset(2027, 3, 28, 1, 30, 0, TimeSpan.FromHours(1)), Cache(), default);

        outcome.DueAt.ShouldBe(new DateTimeOffset(2027, 3, 28, 3, 0, 0, TimeSpan.FromHours(2)));
        outcome.SkipReason.ShouldBeNull();
    }

    [Fact]
    public async Task Postponing_gives_up_after_366_days()
    {
        var calendar = Calendar("never", c => c.On(Enum.GetValues<DayOfWeek>()));
        var set = new CalendarSet([], [calendar], TimeZoneInfo.Utc);

        var outcome = await Calendars.EvaluateAsync(set, Now, Cache(), default);

        outcome.ShouldBe(new CalendarOutcome(Now, SkipReason: "no time allowed by calendar 'never' within 366 days"));
    }

    [Fact]
    public async Task Two_concurrent_claims_start_one_run_of_a_recurring_job_that_buffers_one()
    {
        IJobStorage storage = new InMemoryJobStorage();
        var first = Job();
        var second = Job();
        await storage.EnqueueAsync(first);
        await storage.EnqueueAsync(second);

        var request = new AcquireRequest { NodeId = "a", Queues = ["default"], JobNames = ["sync"], Now = Now };
        var leases = await Task.WhenAll(
            Task.Run(() => storage.AcquireBatchAsync(request with { NodeId = "a" }, 2)),
            Task.Run(() => storage.AcquireBatchAsync(request with { NodeId = "b" }, 2)));

        leases.Sum(l => l.Count).ShouldBe(1);
        (await storage.CountJobsAsync(new JobQuery { RecurringJobName = "sync-42", States = [JobState.Running] })).ShouldBe(1);
        (await storage.CountJobsAsync(new JobQuery { RecurringJobName = "sync-42", States = [JobState.Enqueued] })).ShouldBe(1);
    }

    private static NewJob Job() => new()
    {
        Id = JobId.New(TimeProvider.System),
        JobName = "sync",
        State = JobState.Enqueued,
        CreatedAt = Now,
        DueAt = Now,
        RecurringJobName = "sync-42",
        Overlap = OverlapPolicy.BufferOne,
    };

    private static CalendarDefinition Calendar(string name, Action<CalendarBuilder> configure)
    {
        var definition = new CalendarDefinition(name);
        configure(new CalendarBuilder(definition));
        return definition;
    }

    private static HolidayCache Cache() => new(new ServiceCollection().BuildServiceProvider());
}
