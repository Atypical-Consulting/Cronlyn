using Cronlyn.Engine;

namespace Cronlyn.Tests;

/// <summary>The validation, occurrence and daylight saving time rules of <see cref="ScheduleMath"/> (docs/scheduling.md), case by case.</summary>
public class ScheduleMathTests
{
    private static readonly TimeZoneInfo Brussels = CronSchedule.FindZone("Europe/Brussels");

    private static readonly DateTimeOffset Ten = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_null_name_is_not_valid() => ScheduleMath.IsValidName(null).ShouldBeFalse();

    [Fact]
    public void A_name_that_does_not_start_with_a_letter_or_a_digit_is_refused()
        => Should.Throw<CronlynException>(() => ScheduleMath.ValidateName("-report")).Code.ShouldBe(CronlynErrorCodes.ScheduleInvalid);

    [Theory]
    [InlineData("0 2 * * *", null)]
    [InlineData(null, "00:45:00")]
    public void A_schedule_with_one_timing_is_valid(string? cron, string? interval)
        => Should.NotThrow(() => Validate(new RecurringSchedule { Cron = cron, Interval = interval is null ? null : TimeSpan.Parse(interval, System.Globalization.CultureInfo.InvariantCulture), MaxOccurrences = 1 }));

    public static TheoryData<RecurringSchedule, string> Refused => new()
    {
        { new RecurringSchedule { Cron = "0 2 * * *", Interval = TimeSpan.FromHours(1) }, "The schedule of the recurring job 'report' sets both Cron and Interval." },
        { new RecurringSchedule(), "The schedule of the recurring job 'report' sets neither Cron nor Interval." },
        { new RecurringSchedule { Cron = "0 2 * * *", AfterCompletion = true }, "The schedule of the recurring job 'report' sets AfterCompletion without an Interval." },
        { new RecurringSchedule { Interval = TimeSpan.FromMilliseconds(999) }, "The schedule of the recurring job 'report' has an Interval of 00:00:00.9990000, shorter than 1 second." },
        {
            new RecurringSchedule { Cron = "0 2 * * *", StartAt = Ten, EndAt = Ten.AddTicks(-1) },
            "The schedule of the recurring job 'report' has an EndAt (2026-12-04T09:59:59.9999999+00:00) before its StartAt (2026-12-04T10:00:00.0000000+00:00)."
        },
        { new RecurringSchedule { Cron = "0 2 * * *", MaxOccurrences = 0 }, "The schedule of the recurring job 'report' has MaxOccurrences 0; it must be at least 1." },
        { new RecurringSchedule { Cron = "0 2 * * *", SkipOn = "holidays" }, "The schedule of the recurring job 'report' names the calendar 'holidays' in SkipOn, which is not added." },
        { new RecurringSchedule { Cron = "0 2 * * *", PostponeOn = "holidays" }, "The schedule of the recurring job 'report' names the calendar 'holidays' in PostponeOn, which is not added." },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void An_invalid_schedule_is_refused_with_the_field_it_breaks(RecurringSchedule schedule, string message)
    {
        var refusal = Should.Throw<CronlynException>(() => Validate(schedule));

        (refusal.Code, refusal.Message).ShouldBe((CronlynErrorCodes.ScheduleInvalid, message));
    }

    [Fact]
    public void An_end_equal_to_the_start_and_a_calendar_that_exists_are_accepted()
        => Should.NotThrow(() => ScheduleMath.Validate("report", new RecurringSchedule { Cron = "0 2 * * *", StartAt = Ten, EndAt = Ten, SkipOn = "holidays" }, name => name == "holidays"));

    [Theory]
    [InlineData("0 25 * * *", null, "(Cron)")]
    [InlineData("0 2 * * *", "Mars/Olympus", "(TimeZone)")]
    public void A_cron_or_a_time_zone_that_does_not_parse_is_refused_naming_the_field(string cron, string? zone, string field)
    {
        var refusal = Should.Throw<CronlynException>(() => Validate(new RecurringSchedule { Cron = cron, TimeZone = zone }));

        refusal.Message.ShouldStartWith($"The schedule of the recurring job 'report' is invalid {field}: ");
        refusal.InnerException.ShouldBeOfType<ArgumentException>();
    }

    [Fact]
    public void An_interval_with_an_unknown_time_zone_is_refused()
        => Should.Throw<CronlynException>(() => Validate(new RecurringSchedule { Interval = TimeSpan.FromHours(1), TimeZone = "Mars/Olympus" }))
            .Message.ShouldStartWith("The schedule of the recurring job 'report' is invalid (TimeZone): ");

    [Fact]
    public void A_time_zone_left_out_is_the_same_timing_as_utc()
        => ScheduleMath.SameTiming(new RecurringSchedule { Cron = "0 2 * * *" }, new RecurringSchedule { Cron = "0 2 * * *", TimeZone = "UTC" }).ShouldBeTrue();

    public static TheoryData<RecurringSchedule> OtherTimings =>
    [
        new RecurringSchedule { Cron = "0 3 * * *", Interval = TimeSpan.FromHours(1), AfterCompletion = true, TimeZone = "UTC", StartAt = Ten },
        new RecurringSchedule { Cron = "0 2 * * *", Interval = TimeSpan.FromHours(2), AfterCompletion = true, TimeZone = "UTC", StartAt = Ten },
        new RecurringSchedule { Cron = "0 2 * * *", Interval = TimeSpan.FromHours(1), AfterCompletion = false, TimeZone = "UTC", StartAt = Ten },
        new RecurringSchedule { Cron = "0 2 * * *", Interval = TimeSpan.FromHours(1), AfterCompletion = true, TimeZone = "Europe/Brussels", StartAt = Ten },
        new RecurringSchedule { Cron = "0 2 * * *", Interval = TimeSpan.FromHours(1), AfterCompletion = true, TimeZone = "UTC", StartAt = Ten.AddDays(1) },
    ];

    [Theory]
    [MemberData(nameof(OtherTimings))]
    public void A_change_of_any_timing_field_is_another_timing(RecurringSchedule other)
    {
        var timing = new RecurringSchedule { Cron = "0 2 * * *", Interval = TimeSpan.FromHours(1), AfterCompletion = true, TimeZone = "UTC", StartAt = Ten };

        (ScheduleMath.SameTiming(timing, timing with { }), ScheduleMath.SameTiming(timing, other), ScheduleMath.SameTiming(other, timing)).ShouldBe((true, false, false));
    }

    [Theory]
    [InlineData("2026-12-04T10:30:00+00:00", "2026-12-04T12:00:00+00:00")]
    [InlineData("2026-12-04T12:00:00+00:00", "2026-12-04T13:00:00+00:00")]
    public void A_cron_with_a_future_start_runs_first_at_the_start(string after, string next)
        => ScheduleMath.Next("report", new RecurringSchedule { Cron = "0 * * * *", StartAt = Ten.AddHours(2) }, At(after)).ShouldBe(At(next));

    [Theory]
    [InlineData(false, "2026-12-04T09:00:00+00:00", "2026-12-04T10:00:00+00:00")]
    [InlineData(false, "2026-12-04T11:20:00+00:00", "2026-12-04T12:00:00+00:00")]
    [InlineData(true, "2026-12-04T09:00:00+00:00", "2026-12-04T10:00:00+00:00")]
    [InlineData(true, "2026-12-04T11:20:00+00:00", "2026-12-04T12:20:00+00:00")]
    public void An_interval_with_a_start_keeps_its_slots_unless_it_counts_from_completion(bool afterCompletion, string after, string next)
    {
        var schedule = new RecurringSchedule { Interval = TimeSpan.FromHours(1), StartAt = Ten, AfterCompletion = afterCompletion };

        ScheduleMath.Next("report", schedule, At(after)).ShouldBe(At(next));
    }

    [Theory]
    [InlineData("2026-12-04T11:00:00+00:00", "2026-12-04T12:00:00+00:00")]
    [InlineData("2026-12-04T12:00:00+00:00", null)]
    public void An_occurrence_at_the_end_date_still_runs(string after, string? next)
    {
        var schedule = new RecurringSchedule { Cron = "0 * * * *", EndAt = Ten.AddHours(2) };

        ScheduleMath.Next("report", schedule, At(after)).ShouldBe(next is null ? null : At(next));
    }

    [Fact]
    public void A_daily_interval_that_a_daylight_saving_gap_moved_runs_at_its_own_time_again_the_next_day()
    {
        // 02:15 does not exist on 2027-03-28 in Brussels: that run is at 03:00, the next one at 02:15 again, but only for a fixed-rate interval.
        var schedule = new RecurringSchedule { Interval = TimeSpan.FromDays(1), TimeZone = "Europe/Brussels" };
        var moved = new DateTimeOffset(2027, 3, 28, 3, 0, 0, TimeSpan.FromHours(2));
        var previous = new DateTimeOffset(2027, 3, 27, 2, 15, 0, TimeSpan.FromHours(1));

        ScheduleMath.Next("report", schedule, moved, previous).ShouldBe(new DateTimeOffset(2027, 3, 29, 2, 15, 0, TimeSpan.FromHours(2)));
        ScheduleMath.Next("report", schedule with { AfterCompletion = true }, moved, previous).ShouldBe(new DateTimeOffset(2027, 3, 29, 3, 0, 0, TimeSpan.FromHours(2)));
        ScheduleMath.Next("report", schedule, moved, previous.AddHours(-1)).ShouldBe(new DateTimeOffset(2027, 3, 29, 3, 0, 0, TimeSpan.FromHours(2)));
    }

    [Theory]
    [InlineData(30)]
    [InlineData(10)]
    public void A_local_time_in_the_missing_hour_is_the_transition(int minute)
        => ScheduleMath.Resolve(new DateTime(2027, 3, 28, 2, minute, 0), Brussels).ShouldBe(new DateTimeOffset(2027, 3, 28, 3, 0, 0, TimeSpan.FromHours(2)));

    [Fact]
    public void A_valid_local_time_keeps_its_fraction_of_a_second()
        => ScheduleMath.Resolve(new DateTime(2026, 12, 4, 10, 0, 0, 500), Brussels).ShouldBe(new DateTimeOffset(2026, 12, 4, 10, 0, 0, 500, TimeSpan.FromHours(1)));

    [Fact]
    public void A_daily_slot_read_in_the_hour_clocks_go_back_is_still_ahead()
    {
        // 2027-10-31 is 25 hours long in Brussels: at 08:30 one elapsed day has passed since the 09:00 start, but the 09:00 slot is still ahead.
        var schedule = new RecurringSchedule { Interval = TimeSpan.FromDays(1), StartAt = new DateTimeOffset(2027, 10, 30, 9, 0, 0, TimeSpan.FromHours(2)), TimeZone = "Europe/Brussels" };

        ScheduleMath.Next("report", schedule, new DateTimeOffset(2027, 10, 31, 8, 30, 0, TimeSpan.FromHours(1)))
            .ShouldBe(new DateTimeOffset(2027, 10, 31, 9, 0, 0, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void A_local_time_in_the_repeated_hour_is_its_first_occurrence()
    {
        var resolved = ScheduleMath.Resolve(new DateTime(2027, 10, 31, 2, 30, 0), Brussels);

        (resolved, resolved.Offset).ShouldBe((new DateTimeOffset(2027, 10, 31, 2, 30, 0, TimeSpan.FromHours(2)), TimeSpan.FromHours(2)));
    }

    [Fact]
    public void The_fingerprint_changes_with_the_schedule_and_the_payload()
    {
        var schedule = new RecurringSchedule { Cron = "0 2 * * *" };

        new[] { ScheduleMath.Fingerprint(schedule, "{}"), ScheduleMath.Fingerprint(schedule with { Cron = "0 3 * * *" }, "{}"), ScheduleMath.Fingerprint(schedule, "{\"a\":1}") }
            .Distinct().Count().ShouldBe(3);
    }

    [Fact]
    public void The_legacy_fingerprint_keeps_the_0_1_format()
        => ScheduleMath.LegacyFingerprint("0 2 * * *", "Europe/Brussels").ShouldBe("0.1:0 2 * * *|Europe/Brussels");

    private static void Validate(RecurringSchedule schedule) => ScheduleMath.Validate("report", schedule, _ => false);

    private static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
}
