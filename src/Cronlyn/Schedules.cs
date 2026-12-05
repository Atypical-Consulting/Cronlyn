using System.Globalization;
using System.Text.RegularExpressions;

namespace Cronlyn;

/// <summary>Turns plain English into a schedule (a cron expression, or an interval), and back. Never changes a schedule itself.</summary>
public interface IScheduleParser
{
    /// <summary>Parses a phrase such as "every weekday at 9am Brussels time".</summary>
    /// <exception cref="CronlynException"><c>CRN-SCHED-AMBIGUOUS</c> (with <see cref="CronlynException.Alternatives"/>) or <c>CRN-SCHED-UNRECOGNIZED</c>.</exception>
    Task<ScheduleParseResult> ParseAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Describes a cron expression, for example "Every Sunday at 02:00".</summary>
    string Describe(string cron);

    /// <summary>Describes a schedule: its cron expression, or its interval ("Every 45 minutes").</summary>
    string Describe(RecurringSchedule schedule);
}

/// <param name="Cron">The cron expression; null when the phrase is an interval cron cannot express (see <see cref="Schedule"/>).</param>
/// <param name="TimeZone">The IANA time zone id (<c>UTC</c> when the phrase names none).</param>
/// <param name="NextOccurrences">The next 5 occurrences in that time zone, so a person or an agent can confirm.</param>
public sealed record ScheduleParseResult(string? Cron, string TimeZone, IReadOnlyList<DateTimeOffset> NextOccurrences)
{
    /// <summary>The schedule to store: the cron expression or the interval (with its start), in <see cref="TimeZone"/>.</summary>
    public required RecurringSchedule Schedule { get; init; }
}

/// <summary>The local rules: common phrases, no network, no LLM. <c>Cronlyn.AI</c> decorates it with an LLM fallback.</summary>
/// <remarks>
/// Recognized: "every [N] seconds|minutes|hours" (an interval when N does not divide the minute, hour or day), "hourly",
/// "every day|weekday|weekend|Monday[ and Friday] [at TIME]", "daily", "every N days [at TIME]", "every N weeks on Monday [at TIME]",
/// "every month [on the Nth]", "on the Nth of every month", "on the first|...|last Monday of every month", "on the last day of every month",
/// "monthly", followed by an optional time zone ("Brussels time", "in Europe/Paris", "UTC").
/// </remarks>
internal sealed partial class RuleBasedScheduleParser(TimeProvider timeProvider) : IScheduleParser
{
    private static readonly string[] DayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

    private static readonly string[] MonthNames =
        ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    private static readonly string[] Ordinals = ["first", "second", "third", "fourth", "fifth"];

    private static readonly string[] Regions = ["Europe", "America", "Asia", "Australia", "Africa", "Pacific", "Atlantic"];

    /// <summary>Phrases that give a frequency but not the days and times, each with precise alternatives.</summary>
    private static readonly (string Phrase, string[] Alternatives)[] Ambiguous =
    [
        ("twice a month", ["on the 1st and 15th of every month at 09:00 (0 9 1,15 * *)", "on the 10th and 25th of every month at 09:00 (0 9 10,25 * *)"]),
        ("twice a week", ["every Monday and Thursday at 09:00 (0 9 * * 1,4)", "every Tuesday and Friday at 09:00 (0 9 * * 2,5)"]),
        ("twice a day", ["every day at 09:00 and 21:00 (0 9,21 * * *)", "every 12 hours (0 */12 * * *)"]),
        ("biweekly", ["every Monday and Thursday at 09:00 (0 9 * * 1,4)", "on the 1st and 15th of every month at 09:00 (0 9 1,15 * *)"]),
        ("bimonthly", ["on the 1st and 15th of every month at 09:00 (0 9 1,15 * *)", "on the 1st of every other month at 09:00 (0 9 1 */2 *)"]),
        ("fortnightly", ["on the 1st and 15th of every month at 09:00 (0 9 1,15 * *)", "every Monday at 09:00 (0 9 * * 1)"]),
        ("every other day", ["every day at 09:00 (0 9 * * *)", "on odd days of the month at 09:00 (0 9 1-31/2 * *)"]),
        ("every other week", ["every Monday at 09:00 (0 9 * * 1)", "on the 1st and 15th of every month at 09:00 (0 9 1,15 * *)"]),
        ("a few times a day", ["every 4 hours (0 */4 * * *)", "every day at 09:00, 13:00 and 17:00 (0 9,13,17 * * *)"]),
        ("several times a day", ["every 4 hours (0 */4 * * *)", "every day at 09:00, 13:00 and 17:00 (0 9,13,17 * * *)"]),
    ];

    internal TimeProvider TimeProvider { get; } = timeProvider;

    /// <inheritdoc />
    public Task<ScheduleParseResult> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var phrase = Whitespace().Replace(text.Trim().TrimEnd('.').ToLowerInvariant(), " ");

        foreach (var (ambiguous, alternatives) in Ambiguous)
        {
            if (phrase.Contains(ambiguous, StringComparison.Ordinal))
            {
                throw new CronlynException(
                    CronlynErrorCodes.ScheduleAmbiguous,
                    $"The schedule \"{text}\" is ambiguous: it gives a frequency, not the days and times to run. Did you mean {string.Join(", or ", alternatives)}?",
                    $"Use a precise phrase, for example \"{alternatives[0][..alternatives[0].IndexOf(" (", StringComparison.Ordinal)]}\", or pass a cron expression.")
                {
                    Alternatives = alternatives,
                };
            }
        }

        var (rest, timeZone) = ExtractTimeZone(phrase);
        var now = TimeProvider.GetUtcNow();
        if (MatchInterval(rest, timeZone, now) is { } interval)
        {
            var next = new List<DateTimeOffset>(5);
            for (var at = Engine.ScheduleMath.Next("parse", interval, now); at is { } o && next.Count < 5; at = Engine.ScheduleMath.Next("parse", interval, o))
            {
                next.Add(o);
            }

            return Task.FromResult(new ScheduleParseResult(null, timeZone, next) { Schedule = interval });
        }

        var cron = Match(rest) ?? throw new CronlynException(
            CronlynErrorCodes.ScheduleUnrecognized,
            $"The schedule \"{text}\" is not recognized by the local rules, and no LLM is configured.",
            "Use a phrase such as \"every 15 minutes\", \"every weekday at 9am\" or \"every Sunday at 02:00 Brussels time\", pass a cron expression, or install Cronlyn.AI with an IChatClient for free-form phrases.");

        var schedule = Engine.CronSchedule.Parse(cron, timeZone);
        return Task.FromResult(new ScheduleParseResult(cron, timeZone, schedule.NextOccurrences(now, 5))
        {
            Schedule = new RecurringSchedule { Cron = cron, TimeZone = timeZone == "UTC" ? null : timeZone },
        });
    }

    /// <inheritdoc />
    public string Describe(RecurringSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (schedule.Interval is not { } interval)
        {
            return Describe(schedule.Cron ?? throw new ArgumentException("The schedule has neither a cron expression nor an interval.", nameof(schedule)));
        }

        var (count, unit) = interval switch
        {
            _ when interval.Ticks % TimeSpan.TicksPerDay == 0 => (interval.Ticks / TimeSpan.TicksPerDay, "day"),
            _ when interval.Ticks % TimeSpan.TicksPerHour == 0 => (interval.Ticks / TimeSpan.TicksPerHour, "hour"),
            _ when interval.Ticks % TimeSpan.TicksPerMinute == 0 => (interval.Ticks / TimeSpan.TicksPerMinute, "minute"),
            _ => ((long)interval.TotalSeconds, "second"),
        };
        var text = count == 1 ? $"Every {unit}" : string.Create(CultureInfo.InvariantCulture, $"Every {count} {unit}s");
        return schedule.AfterCompletion ? $"{text} after the end of the previous run" : text;
    }

    /// <summary>
    /// An interval cron cannot express: "every N seconds|minutes|hours" when N does not divide the cycle, "every N days [at TIME]" and
    /// "every N weeks on DAY [at TIME]" (starting at the first such time after <paramref name="now"/>). Null for any other phrase.
    /// </summary>
    private static RecurringSchedule? MatchInterval(string phrase, string timeZone, DateTimeOffset now)
    {
        var zone = timeZone == "UTC" ? null : timeZone;
        foreach (var (regex, cycle, unit) in new[] { (EverySeconds(), 60, TimeSpan.FromSeconds(1)), (EveryMinutes(), 60, TimeSpan.FromMinutes(1)), (EveryHours(), 24, TimeSpan.FromHours(1)) })
        {
            if (regex.Match(phrase) is { Success: true } match && match.Groups["count"].Success
                && int.TryParse(match.Groups["count"].Value, CultureInfo.InvariantCulture, out var every) && every > 0 && (every >= cycle || cycle % every != 0))
            {
                return new RecurringSchedule { Interval = unit * every, TimeZone = zone };
            }
        }

        int count;
        DayOfWeek? weekday = null;
        string time;
        if (EveryDays().Match(phrase) is { Success: true } days)
        {
            count = Number(days.Groups["count"].Value);
            time = days.Groups["time"].Value;
        }
        else if (EveryWeeks().Match(phrase) is { Success: true } weeks)
        {
            count = Number(weeks.Groups["count"].Value) * 7;
            weekday = (DayOfWeek)Array.FindIndex(DayNames, n => n.StartsWith(weeks.Groups["day"].Value, StringComparison.OrdinalIgnoreCase));
            time = weeks.Groups["time"].Value;
        }
        else
        {
            return null;
        }

        if (count < 1 || Time(time) is not var (hour, minute))
        {
            return null;
        }

        var tz = Engine.CronSchedule.FindZone(zone);
        var local = TimeZoneInfo.ConvertTime(now, tz).DateTime;
        var start = local.Date.AddHours(hour).AddMinutes(minute);
        while (start <= local || (weekday is { } day && start.DayOfWeek != day))
        {
            start = start.AddDays(1);
        }

        return new RecurringSchedule { Interval = TimeSpan.FromDays(count), StartAt = Engine.ScheduleMath.Resolve(start, tz), TimeZone = zone };
    }

    /// <inheritdoc />
    public string Describe(string cron)
    {
        Engine.CronSchedule.Parse(cron, null);
        var raw = $"At cron schedule \"{cron}\"";
        var fields = cron.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 6)
        {
            if (fields[1..].All(f => f == "*"))
            {
                return fields[0] == "*" ? "Every second"
                    : fields[0].StartsWith("*/", StringComparison.Ordinal) ? $"Every {fields[0][2..]} seconds"
                    : raw;
            }

            if (fields[0] != "0")
            {
                return raw;
            }

            fields = fields[1..];
        }

        var (minute, hour, day, month, weekday) = (fields[0], fields[1], fields[2], fields[3], fields[4]);
        if ((day != "*" && weekday != "*") || (month != "*" && day == "*"))
        {
            return raw;
        }

        if (hour == "*" || hour.StartsWith("*/", StringComparison.Ordinal))
        {
            var every = hour == "*" ? "hour" : $"{hour[2..]} hours";
            var text = minute switch
            {
                "*" when hour == "*" => "Every minute",
                _ when minute.StartsWith("*/", StringComparison.Ordinal) && hour == "*" => $"Every {minute[2..]} minutes",
                "0" => $"Every {every}",
                _ when IsNumber(minute) => $"Every {every} at minute {minute}",
                _ => null,
            };
            return text is not null && day == "*" && weekday == "*" ? text : raw;
        }

        if (!IsNumber(minute) || !hour.Split(',').All(IsNumber))
        {
            return raw;
        }

        var times = string.Join(" and ", hour.Split(',').Select(h => $"{Number(h):00}:{Number(minute):00}"));
        if (month != "*")
        {
            return IsNumber(month) && IsNumber(day) && Number(month) is >= 1 and <= 12 ? $"Every year on {MonthNames[Number(month) - 1]} {day} at {times}" : raw;
        }

        if (day == "L")
        {
            return $"On the last day of every month at {times}";
        }

        if (day != "*")
        {
            return day.Split(',').All(IsNumber) ? $"Every month on day {string.Join(" and ", day.Split(','))} at {times}" : raw;
        }

        return weekday switch
        {
            "*" => $"Every day at {times}",
            [var d, '#', var n] when char.IsAsciiDigit(d) && n is >= '1' and <= '5'
                => $"On the {Ordinals[n - '1']} {DayNames[(d - '0') % 7]} of every month at {times}",
            [var d, 'L'] when char.IsAsciiDigit(d) => $"On the last {DayNames[(d - '0') % 7]} of every month at {times}",
            "1-5" => $"Every weekday at {times}",
            "0,6" or "6,0" => $"Every Saturday and Sunday at {times}",
            _ when weekday.Split(',').All(IsNumber) => $"Every {string.Join(" and ", weekday.Split(',').Select(d => DayNames[Number(d) % 7]))} at {times}",
            _ => raw,
        };
    }

    private static string? Match(string phrase)
    {
        if (EverySeconds().Match(phrase) is { Success: true } seconds)
        {
            return seconds.Groups["count"].Success ? Interval(seconds.Groups["count"].Value, 60, "*/{0} * * * * *") : "* * * * * *";
        }

        if (EveryMinutes().Match(phrase) is { Success: true } minutes)
        {
            return minutes.Groups["count"].Success ? Interval(minutes.Groups["count"].Value, 60, "*/{0} * * * *") : "* * * * *";
        }

        if (EveryHours().Match(phrase) is { Success: true } hours)
        {
            return hours.Groups["count"].Success ? Interval(hours.Groups["count"].Value, 24, "0 */{0} * * *") : "0 * * * *";
        }

        if (Days().Match(phrase) is { Success: true } days && Time(days.Groups["time"].Value) is var (hour, minute))
        {
            var weekday = days.Groups["days"].Value switch
            {
                "day" or "daily" => "*",
                "weekday" => "1-5",
                "weekend" or "weekend day" => "0,6",
                var names => string.Join(",", DayList().Matches(names)
                    .Select(m => Array.FindIndex(DayNames, n => n.StartsWith(m.Groups["day"].Value, StringComparison.OrdinalIgnoreCase)))),
            };
            return $"{minute} {hour} * * {weekday}";
        }

        if (NthWeekday().Match(phrase) is { Success: true } nth && Time(nth.Groups["time"].Value) is var (nh, nm))
        {
            var d = Array.FindIndex(DayNames, n => n.StartsWith(nth.Groups["day"].Value, StringComparison.OrdinalIgnoreCase));
            var which = nth.Groups["nth"].Value;
            return which == "last" ? $"{nm} {nh} * * {d}L" : $"{nm} {nh} * * {d}#{Array.IndexOf(Ordinals, which) + 1}";
        }

        if (LastDayOfMonth().Match(phrase) is { Success: true } lastDay && Time(lastDay.Groups["time"].Value) is var (lh, lm))
        {
            return $"{lm} {lh} L * *";
        }

        if (Monthly().Match(phrase) is { Success: true } monthly && Time(monthly.Groups["time"].Value) is var (h, m))
        {
            var day = monthly.Groups["day"].Success ? Number(monthly.Groups["day"].Value) : 1;
            return day is >= 1 and <= 31 ? $"{m} {h} {day} * *" : null;
        }

        return null;
    }

    /// <summary>Parses "9am", "9:30 pm", "14:00", "noon", "midnight"; an empty string is midnight. Null when invalid.</summary>
    private static (int Hour, int Minute)? Time(string text)
    {
        text = text.Trim();
        if (text is "" or "midnight")
        {
            return (0, 0);
        }

        if (text == "noon")
        {
            return (12, 0);
        }

        if (TimeOfDay().Match(text) is not { Success: true } match)
        {
            return null;
        }

        var hour = Number(match.Groups["hour"].Value);
        var minute = match.Groups["minute"].Success ? Number(match.Groups["minute"].Value) : 0;
        var suffix = match.Groups["suffix"].Value;
        if (suffix.Length > 0)
        {
            if (hour is < 1 or > 12)
            {
                return null;
            }

            hour = hour % 12 + (suffix == "pm" ? 12 : 0);
        }

        return hour is >= 0 and <= 23 && minute is >= 0 and <= 59 ? (hour, minute) : null;
    }

    /// <summary>Removes a trailing "Brussels time", "New York time", "in Europe/Paris" or "UTC" and returns its IANA id (UTC when none).</summary>
    private static (string Phrase, string TimeZone) ExtractTimeZone(string phrase)
    {
        var words = phrase.Split(' ');
        string Strip(int count)
        {
            var kept = words[..^count];
            return string.Join(' ', kept.Length > 0 && kept[^1] == "in" ? kept[..^1] : kept);
        }

        if (words.Length > 1 && words[^1] is "utc" or "gmt")
        {
            return (Strip(1), "UTC");
        }

        if (words.Length > 1 && words[^1].Contains('/', StringComparison.Ordinal) && FindZone(TitleCase(words[^1], '/')) is { } iana)
        {
            return (Strip(1), iana);
        }

        if (words.Length > 2 && words[^1] == "time")
        {
            if (words[^2] is "utc" or "gmt")
            {
                return (Strip(2), "UTC");
            }

            for (var count = Math.Min(3, words.Length - 2); count >= 1; count--)
            {
                var city = TitleCase(string.Join('_', words[^(count + 1)..^1]), '_');
                if (Regions.Select(region => FindZone($"{region}/{city}")).FirstOrDefault(zone => zone is not null) is { } zone)
                {
                    return (Strip(count + 1), zone);
                }
            }
        }

        return (phrase, "UTC");
    }

    private static string? FindZone(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out _) ? id : null;

    private static string TitleCase(string text, char separator) => string.Join(
        separator == '/' ? "/" : "_",
        text.Split(separator).Select(part => separator == '/' ? TitleCase(part, '_') : part.Length == 0 ? part : char.ToUpperInvariant(part[0]) + part[1..]));

    private static bool IsNumber(string field) => field.Length > 0 && field.All(char.IsAsciiDigit);

    private static int Number(string field) => int.Parse(field, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\s+", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^every (?:(?<count>\d+) )?seconds?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex EverySeconds();

    [GeneratedRegex(@"^every (?:(?<count>\d+) )?minutes?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex EveryMinutes();

    [GeneratedRegex(@"^(?:every (?:(?<count>\d+) )?hours?|hourly)$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex EveryHours();

    [GeneratedRegex(@"^(?:(?:every|each|on) (?<days>day|weekday|weekend day|weekend|(?:(?:sun|mon|tues|wednes|thurs|fri|satur)days?(?:,? (?:and )?|$| ))+?)|(?<days>daily))(?: ?at (?<time>.+))?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Days();

    [GeneratedRegex(@"(?<day>sun|mon|tues|wednes|thurs|fri|satur)day", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DayList();

    [GeneratedRegex(@"^(?:every month(?: on the (?<day>\d{1,2})(?:st|nd|rd|th)?)?|on the (?<day>\d{1,2})(?:st|nd|rd|th)? of every month|monthly)(?: at (?<time>.+))?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Monthly();

    [GeneratedRegex(@"^every (?<count>\d+) days(?: at (?<time>.+))?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex EveryDays();

    [GeneratedRegex(@"^every (?<count>\d+) weeks? on (?<day>sun|mon|tues|wednes|thurs|fri|satur)days?(?: at (?<time>.+))?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex EveryWeeks();

    [GeneratedRegex(@"^on the (?<nth>first|second|third|fourth|fifth|last) (?<day>sun|mon|tues|wednes|thurs|fri|satur)day of every month(?: at (?<time>.+))?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NthWeekday();

    [GeneratedRegex(@"^on the last day of every month(?: at (?<time>.+))?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LastDayOfMonth();

    [GeneratedRegex(@"^(?<hour>\d{1,2})(?::(?<minute>\d{2}))?\s*(?<suffix>am|pm)?$", RegexOptions.ExplicitCapture, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TimeOfDay();

    /// <summary>
    /// "every N units" as a cron step, only when N is a proper divisor of the cycle (60 seconds, 60 minutes, 24 hours): */45 runs at :00 and
    /// :45, 15 minutes apart at the turn of the hour, and */60 is not a valid step, so such phrases are left unrecognized (an LLM parser may
    /// still take them).
    /// </summary>
    private static string? Interval(string n, int cycle, string format)
        => int.TryParse(n, CultureInfo.InvariantCulture, out var every) && every is > 0 && every < cycle && cycle % every == 0
            ? string.Format(CultureInfo.InvariantCulture, format, every)
            : null;
}
