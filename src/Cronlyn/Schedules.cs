namespace Cronlyn;

/// <summary>Turns plain English into a cron expression and a time zone, and back. Never changes a schedule itself.</summary>
public interface IScheduleParser
{
    /// <summary>Parses a phrase such as "every weekday at 9am Brussels time".</summary>
    /// <exception cref="CronlynException"><c>CRN-SCHED-AMBIGUOUS</c> (with <see cref="CronlynException.Alternatives"/>) or <c>CRN-SCHED-UNRECOGNIZED</c>.</exception>
    Task<ScheduleParseResult> ParseAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Describes a cron expression, for example "Every Sunday at 02:00".</summary>
    string Describe(string cron);
}

/// <param name="Cron">The cron expression.</param>
/// <param name="TimeZone">The IANA time zone id (<c>UTC</c> when the phrase names none).</param>
/// <param name="NextOccurrences">The next 5 occurrences in that time zone, so a person or an agent can confirm.</param>
public sealed record ScheduleParseResult(string Cron, string TimeZone, IReadOnlyList<DateTimeOffset> NextOccurrences);

/// <summary>The local rules: common phrases, no network, no LLM. <c>Cronlyn.AI</c> decorates it with an LLM fallback.</summary>
public sealed class RuleBasedScheduleParser(TimeProvider timeProvider) : IScheduleParser
{
    internal TimeProvider TimeProvider { get; } = timeProvider;

    public Task<ScheduleParseResult> ParseAsync(string text, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();

    public string Describe(string cron) => throw new NotImplementedException();
}
