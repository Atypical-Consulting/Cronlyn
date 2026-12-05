using Cronos;

namespace Cronlyn.Engine;

/// <summary>A cron expression (5 fields, or 6 with seconds first) in an IANA time zone, with Cronos's daylight saving time rules.</summary>
/// <remarks>
/// Cronos implements the rules of docs/scheduling.md: a fixed-time occurrence in the missing hour runs at the first valid time after it,
/// one in the repeated hour runs once (the first time), and interval schedules run in both offsets of the repeated hour.
/// </remarks>
internal sealed class CronSchedule
{
    private CronSchedule(string cron, CronExpression expression, TimeZoneInfo zone)
    {
        Cron = cron;
        Expression = expression;
        Zone = zone;
    }

    public string Cron { get; }
    public CronExpression Expression { get; }
    public TimeZoneInfo Zone { get; }

    /// <exception cref="ArgumentException">The expression or the time zone is invalid.</exception>
    public static CronSchedule Parse(string cron, string? timeZone)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cron);
        var fields = cron.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        CronExpression expression;
        try
        {
            expression = CronExpression.Parse(cron, fields == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard);
        }
        catch (CronFormatException exception)
        {
            throw new ArgumentException($"Invalid cron expression '{cron}': {exception.Message}", nameof(cron), exception);
        }

        return new CronSchedule(cron, expression, FindZone(timeZone));
    }

    public static TimeZoneInfo FindZone(string? timeZone)
    {
        if (string.IsNullOrEmpty(timeZone) || timeZone is "UTC" or "Etc/UTC")
        {
            return TimeZoneInfo.Utc;
        }

        return TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone)
            ? zone
            : throw new ArgumentException($"Unknown time zone '{timeZone}'. Use an IANA id such as 'Europe/Brussels'.", nameof(timeZone));
    }

    /// <summary>The first occurrence strictly after <paramref name="after"/>, in the schedule's local offset.</summary>
    public DateTimeOffset? Next(DateTimeOffset after)
        => Expression.GetNextOccurrence(after, Zone) is { } next ? TimeZoneInfo.ConvertTime(next, Zone) : null;

    /// <summary>The occurrences in (<paramref name="after"/>, <paramref name="until"/>], at most <paramref name="max"/>.</summary>
    public IReadOnlyList<DateTimeOffset> Between(DateTimeOffset after, DateTimeOffset until, int max)
        => [.. Expression.GetOccurrences(after, until, Zone, fromInclusive: false, toInclusive: true).Take(max)];

    public IReadOnlyList<DateTimeOffset> NextOccurrences(DateTimeOffset after, int count)
    {
        var result = new List<DateTimeOffset>(count);
        var from = after;
        while (result.Count < count && Next(from) is { } next)
        {
            result.Add(next);
            from = next;
        }

        return result;
    }
}
