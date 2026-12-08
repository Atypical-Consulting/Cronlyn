using System.Diagnostics.CodeAnalysis;
using Cronlyn.Engine;

namespace Cronlyn;

/// <summary>
/// Validates a cron expression and previews its occurrences without a host, a DI container or a storage, with the grammar and the time-zone
/// rules the scheduler runs (<c>RunOn</c>, <c>RecurringSchedule.Cron</c>). Calendars, start, end and maximum occurrences are not applied.
/// </summary>
public static class CronlynCron
{
    private const int MaxCount = 100;

    /// <summary>Checks a cron expression and an IANA time zone (null means UTC), and never throws: <paramref name="error"/> holds the scheduler's message when it returns false.</summary>
    /// <param name="cron">A 5-field cron expression, or 6 with seconds first; <c>H</c> forms are accepted as they stand.</param>
    /// <param name="timeZone">An IANA time zone id such as <c>Europe/Brussels</c>, or null for UTC.</param>
    /// <param name="error">The reason the expression or the time zone is refused, or null when it is valid.</param>
    /// <returns>True when both are valid.</returns>
    public static bool TryParse(string? cron, string? timeZone, [NotNullWhen(false)] out string? error)
    {
        try
        {
            // The validity of an H form does not depend on the job name, so a fixed placeholder stands in for it.
            Parse(cron, timeZone, "preview");
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or OverflowException)
        {
            error = Message(exception);
            return false;
        }
    }

    /// <summary>
    /// The next occurrences of a cron expression strictly after <paramref name="after"/>, in the schedule's local offset, as
    /// <c>IJobScheduler.GetNextOccurrencesAsync</c> returns them but without calendars.
    /// </summary>
    /// <param name="cron">A 5-field cron expression, or 6 with seconds first.</param>
    /// <param name="timeZone">An IANA time zone id such as <c>Europe/Brussels</c>, or null for UTC.</param>
    /// <param name="after">The instant the occurrences must follow.</param>
    /// <param name="count">How many occurrences to return, from 1 to 100.</param>
    /// <param name="recurringJobName">The recurring job's name, which an <c>H</c> expression needs to resolve its times.</param>
    /// <returns>At most <paramref name="count"/> occurrences, fewer when the expression has no more.</returns>
    /// <exception cref="ArgumentException">The expression or the time zone is invalid, or the expression uses <c>H</c> and <paramref name="recurringJobName"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is not between 1 and 100.</exception>
    public static IReadOnlyList<DateTimeOffset> GetNextOccurrences(string cron, string? timeZone, DateTimeOffset after, int count, string? recurringJobName = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, MaxCount);
        try
        {
            if (recurringJobName is null && !string.IsNullOrWhiteSpace(cron) && UsesHash(cron))
            {
                throw new ArgumentException("The cron expression uses H, whose times depend on the recurring job: pass recurringJobName.", nameof(recurringJobName));
            }

            return Parse(cron, timeZone, recurringJobName ?? string.Empty).NextOccurrences(after, count);
        }
        catch (OverflowException exception)
        {
            throw new ArgumentException(Message(exception), nameof(cron), exception);
        }
    }

    private static CronSchedule Parse(string? cron, string? timeZone, string name)
        => string.IsNullOrWhiteSpace(cron)
            ? throw new ArgumentException("The cron expression is empty.", nameof(cron))
            : CronSchedule.Parse(ScheduleMath.ExpandHash(cron, name), timeZone);

    // ExpandHash rewrites exactly the H fields, so a changed field list means the expression uses H (a name such as THU contains an H but is left alone).
    private static bool UsesHash(string cron)
        => !ScheduleMath.ExpandHash(cron, "preview").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .SequenceEqual(cron.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    // ArgumentException.Message appends " (Parameter 'x')"; the scheduler's own message is what a form shows.
    private static string Message(Exception exception)
    {
        if (exception is OverflowException)
        {
            return "Invalid cron expression: a number in an H form is too large.";
        }

        var suffix = $" (Parameter '{(exception as ArgumentException)?.ParamName}')";
        return exception is ArgumentException { ParamName: not null } && exception.Message.EndsWith(suffix, StringComparison.Ordinal)
            ? exception.Message[..^suffix.Length]
            : exception.Message;
    }
}
