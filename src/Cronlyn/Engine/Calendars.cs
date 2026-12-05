using System.Globalization;

namespace Cronlyn.Engine;

/// <summary>A calendar built by <see cref="CalendarBuilder"/>: the times it blocks. A null <see cref="Name"/> is a job's own dates (<c>job.SkipOn(dates)</c>).</summary>
internal sealed class CalendarDefinition(string? name)
{
    public string? Name { get; } = name;

    public string? TimeZone { get; set; }

    public HashSet<DayOfWeek> Days { get; } = [];

    public HashSet<DateOnly> Dates { get; } = [];

    public List<(int Month, int Day)> YearlyDates { get; } = [];

    public List<(TimeOnly From, TimeOnly To)> Windows { get; } = [];

    public List<Func<IServiceProvider, IHolidayProvider>> Providers { get; } = [];

    public HashSet<DateOnly> Exceptions { get; } = [];

    public bool IsEmpty => Days.Count == 0 && Dates.Count == 0 && YearlyDates.Count == 0 && Windows.Count == 0 && Providers.Count == 0;
}

/// <summary>The calendars that apply to one execution: those it skips on, those it is postponed on, and the time zone of those without their own.</summary>
internal sealed record CalendarSet(IReadOnlyList<CalendarDefinition> Skip, IReadOnlyList<CalendarDefinition> Postpone, TimeZoneInfo DefaultZone)
{
    public bool IsEmpty => Skip.Count == 0 && Postpone.Count == 0;
}

/// <summary>A calendar name that this node does not know.</summary>
internal sealed class UnknownCalendarException(string calendar)
    : Exception($"The calendar '{calendar}' is not added on this node.")
{
    public string Calendar { get; } = calendar;
}

/// <summary>Holiday providers' answers, remembered per (calendar, year) for one scheduler cycle or one enqueue call.</summary>
internal sealed class HolidayCache(IServiceProvider services)
{
    private readonly Dictionary<(CalendarDefinition Calendar, int Year), HashSet<DateOnly>> _years = [];

    public async ValueTask<HashSet<DateOnly>> GetAsync(CalendarDefinition calendar, int year, CancellationToken cancellationToken)
    {
        if (!_years.TryGetValue((calendar, year), out var dates))
        {
            dates = [];
            foreach (var provider in calendar.Providers)
            {
                dates.UnionWith(await provider(services).GetHolidaysAsync(year, cancellationToken));
            }

            _years[(calendar, year)] = dates;
        }

        return dates;
    }
}

/// <summary>What the calendars of an execution do to its due time.</summary>
/// <param name="DueAt">When it runs: the due time, or the postponed time.</param>
/// <param name="SkipReason">Why it is skipped; null when it runs.</param>
/// <param name="PostponeReason">Why it was postponed; null when it runs at its due time or is skipped.</param>
internal sealed record CalendarOutcome(DateTimeOffset DueAt, string? SkipReason = null, string? PostponeReason = null)
{
    public bool IsPostponed => PostponeReason is not null;
}

/// <summary>Calendar evaluation: blocked times, skip reasons, postponement. Pure but for the holiday providers behind <see cref="HolidayCache"/>.</summary>
internal static class Calendars
{
    /// <summary>The job metadata key of a skipped execution's reason.</summary>
    public const string SkipReasonKey = "cronlyn.skip_reason";

    /// <summary>The job metadata key of the due time a postponed execution had (UTC, round-trip format).</summary>
    public const string PostponedFromKey = "cronlyn.postponed_from";

    /// <summary>The job metadata key of the reason an execution was postponed.</summary>
    public const string PostponeReasonKey = "cronlyn.postpone_reason";

    /// <summary>The job metadata keys of the calendars one call or one recurring job added, so retries are postponed out of them too.</summary>
    public const string SkipOnKey = "cronlyn.skip_on";

    /// <inheritdoc cref="SkipOnKey"/>
    public const string PostponeOnKey = "cronlyn.postpone_on";

    /// <summary>How far postponing looks for an allowed instant.</summary>
    public const int MaxPostponeDays = 366;

    /// <summary>Fails the start on a calendar that cannot work: a daily window of zero length.</summary>
    public static void Validate(IEnumerable<CalendarDefinition> calendars)
    {
        foreach (var calendar in calendars)
        {
            foreach (var (from, _) in calendar.Windows.Where(w => w.From == w.To))
            {
                throw new CronlynException(
                    CronlynErrorCodes.ScheduleInvalid,
                    $"The calendar '{calendar.Name}' blocks a daily window from {from:HH\\:mm} to {from:HH\\:mm}, which has no length.",
                    "Give Between two different times; to block whole days, use On(days) or On(dates).");
            }

            if (calendar.TimeZone is { } zone)
            {
                try
                {
                    CronSchedule.FindZone(zone);
                }
                catch (ArgumentException exception)
                {
                    throw new CronlynException(CronlynErrorCodes.ScheduleInvalid, $"The calendar '{calendar.Name}' has an invalid time zone: {exception.Message}", "Use an IANA id such as 'Europe/Brussels'.", exception);
                }
            }
        }
    }

    /// <summary>The calendars named here, or <see cref="UnknownCalendarException"/> for the first this node does not know.</summary>
    public static List<CalendarDefinition> Find(CronlynBuilder options, IEnumerable<string?> names)
    {
        var found = new List<CalendarDefinition>();
        foreach (var name in names)
        {
            if (name is not null)
            {
                found.Add(options.Calendars.TryGetValue(name, out var calendar) ? calendar : throw new UnknownCalendarException(name));
            }
        }

        return found;
    }

    /// <summary>
    /// What the calendars do to an execution due at <paramref name="due"/>: a skip calendar that blocks it skips it; otherwise a postpone
    /// calendar that blocks it moves it to the first instant no calendar blocks, within <see cref="MaxPostponeDays"/> days (else it is skipped).
    /// A blocked day moves to the same local time on the next day; a blocked daily window moves to its end.
    /// </summary>
    public static async ValueTask<CalendarOutcome> EvaluateAsync(CalendarSet set, DateTimeOffset due, HolidayCache cache, CancellationToken cancellationToken)
    {
        if (set.IsEmpty)
        {
            return new CalendarOutcome(due);
        }

        if (await FirstBlockAsync(set.Skip, set, due, cache, cancellationToken) is { } skip)
        {
            return new CalendarOutcome(due, SkipReason: skip.Reason);
        }

        if (await FirstBlockAsync(set.Postpone, set, due, cache, cancellationToken) is not { } first)
        {
            return new CalendarOutcome(due);
        }

        var limit = due.AddDays(MaxPostponeDays);
        var block = first;
        var at = due;
        while (true)
        {
            at = block.WindowEnd ?? ScheduleMath.Resolve(TimeZoneInfo.ConvertTime(at, block.Zone).DateTime.AddDays(1), block.Zone);
            if (at > limit)
            {
                return new CalendarOutcome(due, SkipReason: $"no time allowed by calendar '{first.Calendar.Name}' within {MaxPostponeDays} days");
            }

            block = await FirstBlockAsync(set.Skip, set, at, cache, cancellationToken)
                ?? await FirstBlockAsync(set.Postpone, set, at, cache, cancellationToken);
            if (block is null)
            {
                return new CalendarOutcome(at, PostponeReason: first.Reason);
            }
        }
    }

    /// <summary>True when some calendar of the set blocks <paramref name="at"/>.</summary>
    public static async ValueTask<bool> IsBlockedAsync(CalendarSet set, DateTimeOffset at, HolidayCache cache, CancellationToken cancellationToken)
        => await FirstBlockAsync(set.Skip, set, at, cache, cancellationToken) is not null
           || await FirstBlockAsync(set.Postpone, set, at, cache, cancellationToken) is not null;

    /// <summary>The first instant at or after <paramref name="at"/> that no calendar of the set blocks (a retry is moved there), or <paramref name="at"/> when there is none within the limit.</summary>
    public static async ValueTask<DateTimeOffset> FirstAllowedAsync(CalendarSet set, DateTimeOffset at, HolidayCache cache, CancellationToken cancellationToken)
    {
        var all = new CalendarSet([], [.. set.Skip, .. set.Postpone], set.DefaultZone);
        var outcome = await EvaluateAsync(all, at, cache, cancellationToken);
        return outcome.SkipReason is null ? outcome.DueAt : at;
    }

    private static async ValueTask<Block?> FirstBlockAsync(
        IReadOnlyList<CalendarDefinition> calendars, CalendarSet set, DateTimeOffset at, HolidayCache cache, CancellationToken cancellationToken)
    {
        foreach (var calendar in calendars)
        {
            if (await BlockAsync(calendar, set.DefaultZone, at, cache, cancellationToken) is { } block)
            {
                return block;
            }
        }

        return null;
    }

    /// <summary>Why <paramref name="calendar"/> blocks <paramref name="at"/>, or null. Dates first, then days of the week, then daily windows.</summary>
    public static async ValueTask<Block?> BlockAsync(
        CalendarDefinition calendar, TimeZoneInfo defaultZone, DateTimeOffset at, HolidayCache cache, CancellationToken cancellationToken)
    {
        var zone = calendar.TimeZone is { } id ? CronSchedule.FindZone(id) : defaultZone;
        var local = TimeZoneInfo.ConvertTime(at, zone).DateTime;
        var date = DateOnly.FromDateTime(local);
        if (calendar.Exceptions.Contains(date))
        {
            return null;
        }

        var where = calendar.Name is null ? "" : $" in calendar '{calendar.Name}'";
        if (calendar.Dates.Contains(date)
            || calendar.YearlyDates.Contains((date.Month, date.Day))
            || (calendar.Providers.Count > 0 && (await cache.GetAsync(calendar, date.Year, cancellationToken)).Contains(date)))
        {
            return new Block(calendar, zone, $"holiday {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}{where}", null);
        }

        if (calendar.Days.Contains(date.DayOfWeek))
        {
            return new Block(calendar, zone, $"{date.DayOfWeek}{where}", null);
        }

        var time = TimeOnly.FromDateTime(local);
        foreach (var (from, to) in calendar.Windows)
        {
            if (from < to ? time >= from && time < to : time >= from || time < to)
            {
                var endDate = to > time ? date : date.AddDays(1);
                var end = ScheduleMath.Resolve(endDate.ToDateTime(to), zone);
                return new Block(calendar, zone, string.Create(CultureInfo.InvariantCulture, $"{from:HH\\:mm}-{to:HH\\:mm}{where}"), end);
            }
        }

        return null;
    }

    /// <summary>A calendar blocking an instant: the reason, the calendar's zone, and for a daily window the instant it ends.</summary>
    internal sealed record Block(CalendarDefinition Calendar, TimeZoneInfo Zone, string Reason, DateTimeOffset? WindowEnd);
}
