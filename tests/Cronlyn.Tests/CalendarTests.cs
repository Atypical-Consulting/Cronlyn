using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>What blocks an instant in a calendar, and the reason it gives (docs/scheduling.md "Holidays and calendars"), rule by rule.</summary>
public class CalendarTests
{
    private static readonly DateTimeOffset Christmas = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

    public static TheoryData<string, string?> Holidays =>
    [
        ("date", "holiday 2026-12-25 in calendar 'holidays'"),
        ("yearly", "holiday 2026-12-25 in calendar 'holidays'"),
        ("provider", "holiday 2026-12-25 in calendar 'holidays'"),
        ("provider-other-day", null),
        ("except", null),
    ];

    [Theory]
    [MemberData(nameof(Holidays))]
    public async Task Each_kind_of_holiday_blocks_its_date_on_its_own(string kind, string? reason)
    {
        var calendar = Calendar("holidays", c => _ = kind switch
        {
            "date" => c.On(new DateOnly(2026, 12, 25)),
            "yearly" => c.EveryYearOn(12, 25),
            "provider" => c.Holidays(_ => new Provider(new DateOnly(2026, 12, 25))),
            "provider-other-day" => c.Holidays(_ => new Provider(new DateOnly(2026, 12, 26))),
            _ => c.On(new DateOnly(2026, 12, 25)).Except(new DateOnly(2026, 12, 25)),
        });

        ((await Calendars.BlockAsync(calendar, TimeZoneInfo.Utc, Christmas, Cache(), default))?.Reason).ShouldBe(reason);
    }

    [Fact]
    public async Task A_holiday_provider_is_asked_once_per_year_and_calendar()
    {
        var provider = new Provider(new DateOnly(2026, 12, 25));
        var calendar = Calendar("holidays", c => c.Holidays(_ => provider));
        var cache = Cache();

        await Calendars.BlockAsync(calendar, TimeZoneInfo.Utc, Christmas, cache, default);
        await Calendars.BlockAsync(calendar, TimeZoneInfo.Utc, Christmas.AddDays(1), cache, default);
        await Calendars.BlockAsync(calendar, TimeZoneInfo.Utc, Christmas.AddDays(10), cache, default);

        provider.Years.ShouldBe([2026, 2027]);
    }

    [Theory]
    [InlineData("weekend", "Friday in calendar 'weekend'")]
    [InlineData(null, "Friday")]
    public async Task A_blocked_day_of_the_week_names_the_day_and_the_calendar(string? name, string reason)
    {
        var calendar = new CalendarDefinition(name);
        calendar.Days.Add(DayOfWeek.Friday);

        (await Calendars.BlockAsync(calendar, TimeZoneInfo.Utc, Christmas, Cache(), default))!.Reason.ShouldBe(reason);
    }

    [Theory]
    [InlineData(9, 0, false)]
    [InlineData(10, 0, true)]
    [InlineData(11, 59, true)]
    [InlineData(12, 0, false)]
    public async Task A_daily_window_blocks_from_its_start_to_just_before_its_end(int hour, int minute, bool blocked)
    {
        var calendar = Calendar("lunch", c => c.Between(new TimeOnly(10, 0), new TimeOnly(12, 0)));

        var block = await Calendars.BlockAsync(calendar, TimeZoneInfo.Utc, new DateTimeOffset(2026, 12, 25, hour, minute, 0, TimeSpan.Zero), Cache(), default);

        (block?.Reason, block?.WindowEnd).ShouldBe(blocked ? ("10:00-12:00 in calendar 'lunch'", new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero)) : (null, null));
    }

    [Theory]
    [InlineData(21, 59, false)]
    [InlineData(22, 0, true)]
    [InlineData(6, 59, true)]
    [InlineData(7, 0, false)]
    public async Task A_window_across_midnight_blocks_from_its_start_to_just_before_its_end(int hour, int minute, bool blocked)
    {
        var calendar = Calendar("night", c => c.Between(new TimeOnly(22, 0), new TimeOnly(7, 0)));

        var block = await Calendars.BlockAsync(calendar, TimeZoneInfo.Utc, new DateTimeOffset(2026, 12, 25, hour, minute, 0, TimeSpan.Zero), Cache(), default);

        (block is not null).ShouldBe(blocked);
    }

    [Fact]
    public async Task A_retry_in_a_blocked_window_moves_to_its_end_and_one_never_allowed_keeps_its_time()
    {
        var lunch = Calendar("lunch", c => c.Between(new TimeOnly(10, 0), new TimeOnly(12, 0)));
        var never = Calendar("never", c => c.On(Enum.GetValues<DayOfWeek>()));

        (await Calendars.FirstAllowedAsync(new CalendarSet([lunch], [], TimeZoneInfo.Utc), Christmas, Cache(), default)).ShouldBe(Christmas.AddHours(2));
        (await Calendars.FirstAllowedAsync(new CalendarSet([never], [], TimeZoneInfo.Utc), Christmas, Cache(), default)).ShouldBe(Christmas);
    }

    [Fact]
    public void A_window_of_no_length_fails_the_start()
    {
        var refusal = Should.Throw<CronlynException>(() => Calendars.Validate([Calendar("odd", c => c.Between(new TimeOnly(9, 0), new TimeOnly(9, 0)))]));

        (refusal.Code, refusal.Message).ShouldBe((CronlynErrorCodes.ScheduleInvalid, "The calendar 'odd' blocks a daily window from 09:00 to 09:00, which has no length."));
    }

    [Fact]
    public void An_unknown_calendar_time_zone_fails_the_start()
        => Should.Throw<CronlynException>(() => Calendars.Validate([Calendar("odd", c => c.InTimeZone("Mars/Olympus"))]))
            .Message.ShouldStartWith("The calendar 'odd' has an invalid time zone: ");

    [Theory]
    [InlineData(25, JobState.Skipped)]
    [InlineData(26, JobState.Succeeded)]
    public async Task A_recurring_job_skips_the_dates_it_names(int day, JobState state)
    {
        var start = new DateTimeOffset(2026, 12, 25, 10, 5, 0, TimeSpan.Zero);
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddHourlyJob(job => job.RunOn("0 * * * *").SkipOn(new DateOnly(2026, 12, day))), now: start);
        await host.RunUntilDoneAsync(maxClockMoves: 0);
        host.Clock.SetUtcNow(start.AddHours(1));
        await host.RunUntilDoneAsync(maxClockMoves: 0);

        var jobs = (await host.Storage.QueryJobsAsync(new JobQuery { JobName = "hourly", Limit = 10 })).Items;
        jobs.Select(j => j.State).ShouldBe([state]);
    }

    private static CalendarDefinition Calendar(string name, Action<CalendarBuilder> configure)
    {
        var definition = new CalendarDefinition(name);
        configure(new CalendarBuilder(definition));
        return definition;
    }

    private static HolidayCache Cache() => new(new ServiceCollection().BuildServiceProvider());

    private sealed class Provider(params DateOnly[] holidays) : IHolidayProvider
    {
        public List<int> Years { get; } = [];

        public ValueTask<IReadOnlyCollection<DateOnly>> GetHolidaysAsync(int year, CancellationToken cancellationToken)
        {
            Years.Add(year);
            return ValueTask.FromResult<IReadOnlyCollection<DateOnly>>(holidays);
        }
    }
}
