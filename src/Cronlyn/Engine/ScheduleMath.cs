using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cronlyn.Engine;

/// <summary>
/// The pure computations of a <see cref="RecurringSchedule"/>: names, validation, <c>H</c> expansion, the next occurrence of a cron expression
/// or an interval, local times across daylight saving time, and fingerprints. No storage, no clock.
/// </summary>
internal static partial class ScheduleMath
{
    /// <summary>A whole-day interval keeps the local time; a shorter one is elapsed time.</summary>
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    /// <summary>The recurring job names Cronlyn accepts: URL-safe, 1 to 200 characters.</summary>
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:@-]{0,199}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^H(?:\((?<from>\d+)-(?<to>\d+)\))?(?:/(?<step>\d+))?$", RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HashField();

    public static bool IsValidName(string? name) => name is not null && NamePattern().IsMatch(name);

    /// <summary>Throws <see cref="CronlynErrorCodes.ScheduleInvalid"/> unless <paramref name="name"/> is a valid recurring job name.</summary>
    public static void ValidateName(string? name)
    {
        if (!IsValidName(name))
        {
            throw Invalid(
                $"The recurring job name '{name}' is invalid: it must start with a letter or a digit, then use only letters, digits and . _ : @ -, at most 200 characters.",
                "Use a name such as 'sync-customer-42'.");
        }
    }

    /// <summary>
    /// Throws <see cref="CronlynErrorCodes.ScheduleInvalid"/>, naming the field, unless the schedule is valid for the recurring job
    /// <paramref name="name"/>; <paramref name="calendarExists"/> checks <see cref="RecurringSchedule.SkipOn"/> and <see cref="RecurringSchedule.PostponeOn"/>.
    /// </summary>
    public static void Validate(string name, RecurringSchedule schedule, Func<string, bool> calendarExists)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var subject = $"The schedule of the recurring job '{name}'";
        if (schedule.Cron is not null && schedule.Interval is not null)
        {
            throw Invalid($"{subject} sets both Cron and Interval.", "Keep Cron or Interval, not both.");
        }

        if (schedule.Cron is null && schedule.Interval is null)
        {
            throw Invalid($"{subject} sets neither Cron nor Interval.", "Set Cron, for example \"0 2 * * *\", or Interval, for example \"00:45:00\".");
        }

        if (schedule.AfterCompletion && schedule.Interval is null)
        {
            throw Invalid($"{subject} sets AfterCompletion without an Interval.", "AfterCompletion applies to an Interval: replace Cron with Interval, or remove AfterCompletion.");
        }

        if (schedule.Interval is { } interval && interval < TimeSpan.FromSeconds(1))
        {
            throw Invalid($"{subject} has an Interval of {interval}, shorter than 1 second.", "Use an Interval of at least 1 second.");
        }

        if (schedule.EndAt is { } end && schedule.StartAt is { } start && end < start)
        {
            throw Invalid($"{subject} has an EndAt ({end:O}) before its StartAt ({start:O}).", "Set EndAt after StartAt.");
        }

        if (schedule.MaxOccurrences is < 1)
        {
            throw Invalid($"{subject} has MaxOccurrences {schedule.MaxOccurrences}; it must be at least 1.", "Set MaxOccurrences to 1 or more, or leave it null.");
        }

        try
        {
            if (schedule.Cron is { } cron)
            {
                CronSchedule.Parse(ExpandHash(cron, name), schedule.TimeZone);
            }
            else
            {
                CronSchedule.FindZone(schedule.TimeZone);
            }
        }
        catch (ArgumentException exception)
        {
            throw Invalid($"{subject} is invalid ({(exception.ParamName == "timeZone" ? "TimeZone" : "Cron")}): {exception.Message}", "Fix the cron expression or the IANA time zone.", exception);
        }

        foreach (var (field, calendar) in new[] { ("SkipOn", schedule.SkipOn), ("PostponeOn", schedule.PostponeOn) })
        {
            if (calendar is not null && !calendarExists(calendar))
            {
                throw Invalid($"{subject} names the calendar '{calendar}' in {field}, which is not added.", $"Call cronlyn.AddCalendar(\"{calendar}\", ...) on every node, or fix the name.");
            }
        }
    }

    /// <summary>True when the two schedules have the same timing (cron or interval, after completion, time zone, start); a change of it restarts the cursor.</summary>
    public static bool SameTiming(RecurringSchedule a, RecurringSchedule b)
        => a.Cron == b.Cron && a.Interval == b.Interval && a.AfterCompletion == b.AfterCompletion
           && (a.TimeZone ?? "UTC") == (b.TimeZone ?? "UTC") && a.StartAt == b.StartAt;

    /// <summary>
    /// Replaces each <c>H</c> field of a cron expression with a value derived from FNV-1a (32 bits) over the UTF-8 bytes of
    /// <c>{name}/{position}</c>: <c>H</c>, <c>H(a-b)</c>, <c>H/n</c>, <c>H(a-b)/n</c>. Day of month draws from 1 to 28.
    /// </summary>
    public static string ExpandHash(string cron, string name)
    {
        if (!cron.Contains('H', StringComparison.Ordinal))
        {
            return cron;
        }

        var fields = cron.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // minute, hour, day of month, month, day of week; seconds first in a 6-field expression
        (int Min, int Max)[] ranges = fields.Length == 6
            ? [(0, 59), (0, 59), (0, 23), (1, 28), (1, 12), (0, 6)]
            : [(0, 59), (0, 23), (1, 28), (1, 12), (0, 6)];
        for (var position = 0; position < fields.Length && position < ranges.Length; position++)
        {
            if (HashField().Match(fields[position]) is not { Success: true } match)
            {
                continue;
            }

            var hash = Fnv1a($"{name}/{position}");
            var (min, max) = ranges[position];
            if (match.Groups["from"].Success)
            {
                (min, max) = (Number(match.Groups["from"].Value), Number(match.Groups["to"].Value));
                if (min > max)
                {
                    throw new ArgumentException($"Invalid cron expression '{cron}': the range of H({min}-{max}) is empty.", nameof(cron));
                }
            }

            if (match.Groups["step"].Success)
            {
                var step = Number(match.Groups["step"].Value);
                if (step < 1)
                {
                    throw new ArgumentException($"Invalid cron expression '{cron}': the step of {fields[position]} must be at least 1.", nameof(cron));
                }

                fields[position] = string.Create(CultureInfo.InvariantCulture, $"{min + (int)(hash % (uint)step)}-{max}/{step}");
            }
            else
            {
                fields[position] = (min + (int)(hash % (uint)(max - min + 1))).ToString(CultureInfo.InvariantCulture);
            }
        }

        return string.Join(' ', fields);
    }

    /// <summary>FNV-1a, 32 bits, over the UTF-8 bytes of <paramref name="text"/>: stable across processes and versions, unlike <see cref="string.GetHashCode()"/>.</summary>
    public static uint Fnv1a(string text)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            hash = (hash ^ b) * 16777619u;
        }

        return hash;
    }

    /// <summary>
    /// The first occurrence strictly after <paramref name="after"/>, in the schedule's time zone, or null when there is none (past
    /// <see cref="RecurringSchedule.EndAt"/>). <see cref="RecurringSchedule.MaxOccurrences"/> is the caller's business. An interval without a
    /// start time steps from <paramref name="after"/> (the creation, the previous occurrence, or the change that restarted the cursor).
    /// When the caller knows <paramref name="previous"/>, the occurrence before <paramref name="after"/>, and <paramref name="after"/> is one
    /// interval after it, the step starts from the local time <paramref name="after"/> was meant for: a whole-day interval at 02:15 that a
    /// daylight saving gap moved to 03:00 one day runs at 02:15 again the next.
    /// </summary>
    public static DateTimeOffset? Next(string name, RecurringSchedule schedule, DateTimeOffset after, DateTimeOffset? previous = null)
    {
        var zone = CronSchedule.FindZone(schedule.TimeZone);
        DateTimeOffset? next;
        if (schedule.Cron is { } cron)
        {
            var from = schedule.StartAt is { } start && start > after ? start.AddTicks(-1) : after;
            next = CronSchedule.Parse(ExpandHash(cron, name), schedule.TimeZone).Next(from);
        }
        else
        {
            var interval = schedule.Interval!.Value;
            next = schedule.StartAt is { } anchor && after < anchor
                ? TimeZoneInfo.ConvertTime(anchor, zone)
                : schedule.StartAt is { } start && !schedule.AfterCompletion
                ? NextSlot(start, interval, zone, after)
                : previous is { } earlier && !schedule.AfterCompletion && Step(earlier, interval, zone, 1) == after
                    ? Step(earlier, interval, zone, 2)
                    : Step(after, interval, zone, 1);
        }

        return next is { } value && !(value > schedule.EndAt) ? value : null;
    }

    /// <summary>
    /// The first <c>anchor + k × interval</c> strictly after <paramref name="after"/>, k of either sign (before or after the anchor); whole days
    /// step the local date from the anchor's local time.
    /// </summary>
    public static DateTimeOffset NextSlot(DateTimeOffset anchor, TimeSpan interval, TimeZoneInfo zone, DateTimeOffset after)
    {
        var k = (after - anchor).Ticks / interval.Ticks;
        while (Step(anchor, interval, zone, k) > after)
        {
            k--;
        }

        while (Step(anchor, interval, zone, k) <= after)
        {
            k++;
        }

        return Step(anchor, interval, zone, k);
    }

    /// <summary><paramref name="from"/> plus <paramref name="count"/> intervals: whole days on the local calendar at the same local time, shorter ones in elapsed time.</summary>
    public static DateTimeOffset Step(DateTimeOffset from, TimeSpan interval, TimeZoneInfo zone, long count)
    {
        if (interval.Ticks % Day.Ticks != 0)
        {
            return TimeZoneInfo.ConvertTime(from + (interval * count), zone);
        }

        var local = TimeZoneInfo.ConvertTime(from, zone).DateTime;
        return Resolve(local.AddDays(count * (interval.Ticks / Day.Ticks)), zone);
    }

    /// <summary>
    /// The instant of a local time with the cron daylight saving time rules: a time in the missing hour is the first valid instant after it
    /// (the transition), a time in the repeated hour is its first occurrence.
    /// </summary>
    public static DateTimeOffset Resolve(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsAmbiguousTime(local))
        {
            return new DateTimeOffset(local, zone.GetAmbiguousTimeOffsets(local).Max());
        }

        if (!zone.IsInvalidTime(local))
        {
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        }

        // In the gap: the transition is between the instant read with the offset after it and the one read with the offset before it.
        var before = zone.GetUtcOffset(local.AddHours(-6));
        var after = zone.GetUtcOffset(local.AddHours(6));
        var low = DateTime.SpecifyKind(local - after, DateTimeKind.Utc).Ticks;
        var high = DateTime.SpecifyKind(local - before, DateTimeKind.Utc).Ticks;
        while (high - low > TimeSpan.TicksPerSecond)
        {
            var middle = low + ((high - low) / 2);
            if (TimeZoneInfo.ConvertTime(new DateTimeOffset(middle, TimeSpan.Zero), zone).DateTime >= local)
            {
                high = middle;
            }
            else
            {
                low = middle;
            }
        }

        var transition = new DateTimeOffset(high - (high % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        return TimeZoneInfo.ConvertTime(transition, zone);
    }

    /// <summary>The schedule as stored and sent over MCP and HTTP: camelCase JSON, defaults left out.</summary>
    public static string ToJson(RecurringSchedule schedule) => JsonSerializer.Serialize(schedule, RecurringScheduleJsonContext.Default.RecurringSchedule);

    /// <summary>Reads a schedule written by <see cref="ToJson"/>, an MCP or an HTTP caller; unknown members throw <see cref="JsonException"/>.</summary>
    public static RecurringSchedule FromJson(string json)
        => JsonSerializer.Deserialize(json, RecurringScheduleJsonContext.Default.RecurringSchedule)
           ?? throw new JsonException("A schedule cannot be null.");

    /// <summary>The fingerprint of a declaration: a runtime change of a declared recurring job is kept until the declaration's fingerprint changes.</summary>
    public static string Fingerprint(RecurringSchedule schedule, string? payload)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{ToJson(schedule)}\n{payload}")));

    /// <summary>The fingerprint 0.1 rows carry after the migration: <c>0.1:{CodeCron}|{CodeTimeZone}</c>. Remove in 0.3.</summary>
    public static string LegacyFingerprint(string? cron, string? timeZone) => $"0.1:{cron}|{timeZone}";

    /// <summary>The occurrence key of an execution: one execution per occurrence across nodes.</summary>
    public static string OccurrenceKey(string recurringJobName, DateTimeOffset occurrence) => $"{recurringJobName}@{occurrence.UtcDateTime:O}";

    private static int Number(string digits) => int.Parse(digits, CultureInfo.InvariantCulture);

    private static CronlynException Invalid(string message, string fix, Exception? inner = null) => new(CronlynErrorCodes.ScheduleInvalid, message, fix, inner);
}
