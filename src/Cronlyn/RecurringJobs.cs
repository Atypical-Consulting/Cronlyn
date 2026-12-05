using System.Text.Json.Serialization;

namespace Cronlyn;

/// <summary>
/// The "when" of a recurring job: a cron expression or a fixed interval, with its time zone, start, end, maximum number of occurrences and
/// calendars. One value type for code, runtime calls, configuration, MCP and HTTP JSON. An invalid combination is refused with
/// <see cref="CronlynErrorCodes.ScheduleInvalid"/>, naming the field.
/// </summary>
public sealed record RecurringSchedule
{
    /// <summary>A cron expression (5 fields, or 6 with seconds first); <c>L</c>, <c>W</c>, <c>#</c> and <c>H</c> are allowed. Set it or <see cref="Interval"/>, not both.</summary>
    public string? Cron { get; init; }

    /// <summary>A fixed interval, at least 1 second, instead of <see cref="Cron"/>; whole days keep the wall-clock time across daylight saving time.</summary>
    public TimeSpan? Interval { get; init; }

    /// <summary>With <see cref="Interval"/>: the interval is measured from the end of the previous run instead of from the start time.</summary>
    public bool AfterCompletion { get; init; }

    /// <summary>The IANA time zone the schedule is read in; UTC when null.</summary>
    public string? TimeZone { get; init; }

    /// <summary>No occurrence before this instant (inclusive); the anchor of an <see cref="Interval"/>, else the recurring job's creation.</summary>
    public DateTimeOffset? StartAt { get; init; }

    /// <summary>No occurrence after this instant (inclusive); the recurring job has ended once it is past.</summary>
    public DateTimeOffset? EndAt { get; init; }

    /// <summary>The recurring job ends after this many occurrences (overlap skips count, calendar skips do not); at least 1.</summary>
    public int? MaxOccurrences { get; init; }

    /// <summary>The name of a calendar (<see cref="CronlynBuilder.AddCalendar(string, Action{CalendarBuilder})"/>) whose blocked times record an occurrence as <see cref="JobState.Skipped"/>.</summary>
    public string? SkipOn { get; init; }

    /// <summary>The name of a calendar whose blocked times move an occurrence to the next instant it allows.</summary>
    public string? PostponeOn { get; init; }
}

/// <summary>Who declared a recurring job, which decides what removes it.</summary>
public enum RecurringJobSource
{
    /// <summary>Declared in code with <c>job.RunOn(...)</c>; removed at the next start of a node that registers the job type once the declaration is deleted.</summary>
    Code,

    /// <summary>Declared in configuration with <see cref="CronlynBuilder.AddRecurringJobs"/>; removed at the next start of a node that read the section once the entry is deleted or disabled.</summary>
    Configuration,

    /// <summary>Created at runtime (<see cref="IJobScheduler.AddOrUpdateRecurringAsync(string, string, RecurringSchedule, System.Text.Json.JsonElement?, CancellationToken)"/>, MCP, the dashboard); removed only by <see cref="IJobScheduler.RemoveRecurringAsync"/>.</summary>
    Runtime,
}

/// <summary>What <see cref="IJobScheduler.AddOrUpdateRecurringAsync(string, string, RecurringSchedule, System.Text.Json.JsonElement?, CancellationToken)"/> did.</summary>
public enum RecurringJobChange
{
    /// <summary>The recurring job did not exist and was created.</summary>
    Created,

    /// <summary>Its schedule or payload changed.</summary>
    Updated,

    /// <summary>The same schedule and payload were already stored: nothing was written or audited.</summary>
    Unchanged,
}

/// <summary>A recurring job: one schedule of a job type, with its own name, payload and schedule.</summary>
public sealed record RecurringJob
{
    /// <summary>The recurring job's name, unique across job types; the schedule declared with <c>job.RunOn(...)</c> is named after the job.</summary>
    public required string Name { get; init; }

    /// <summary>The job type each occurrence runs.</summary>
    public required string JobName { get; init; }

    /// <summary>When the recurring job recurs.</summary>
    public required RecurringSchedule Schedule { get; init; }

    /// <summary>The payload as JSON that each occurrence is enqueued with; null for none.</summary>
    public string? Payload { get; init; }

    /// <summary>Who declared it: code, configuration or a runtime call.</summary>
    public RecurringJobSource Source { get; init; }

    /// <summary>True while paused: no occurrence is created.</summary>
    public bool IsPaused { get; init; }

    /// <summary>Why it was paused, as given by the person who paused it; null when not paused or no reason was given.</summary>
    public string? PauseReason { get; init; }

    /// <summary>Who paused it; null when not paused.</summary>
    public string? PausedBy { get; init; }

    /// <summary>When it was paused; null when not paused.</summary>
    public DateTimeOffset? PausedAt { get; init; }

    /// <summary>When the recurring job was created.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>The last occurrence claimed (run, skipped or dropped by the misfire policy).</summary>
    public DateTimeOffset? LastOccurrence { get; init; }

    /// <summary>When the next occurrence is due; null once the recurring job has ended (end date passed, maximum reached).</summary>
    public DateTimeOffset? NextDueAt { get; init; }

    /// <summary>The occurrences counted toward <see cref="RecurringSchedule.MaxOccurrences"/> since the timing last changed.</summary>
    public int OccurrenceCount { get; init; }

    /// <summary>When the definition was last changed.</summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Who last changed it: an authenticated identity, <c>code</c> or <c>startup:&lt;node&gt;</c>.</summary>
    public string? UpdatedBy { get; init; }

    /// <summary>The compare-and-set version of the definition, bumped by every definition change (not by an occurrence claim).</summary>
    internal long Revision { get; init; }

    /// <summary>The fingerprint of the declaration last seeded (code or configuration); a runtime change is kept until it changes.</summary>
    internal string? SeedFingerprint { get; init; }

    /// <summary>An occurrence claimed by a node that has not stored its execution yet.</summary>
    internal DateTimeOffset? PendingOccurrence { get; init; }

    /// <summary>When <see cref="PendingOccurrence"/> was claimed; a marker older than 1 minute is taken over by another node.</summary>
    internal DateTimeOffset? PendingSince { get; init; }
}

/// <summary>Builds a calendar: the times jobs that name it do not run. Every method but <see cref="Except"/> adds blocked times.</summary>
public sealed class CalendarBuilder
{
    internal CalendarBuilder(Engine.CalendarDefinition definition) => Definition = definition;

    internal Engine.CalendarDefinition Definition { get; }

    /// <summary>The IANA time zone the calendar's dates and hours are read in; else the recurring job's, else UTC.</summary>
    public CalendarBuilder InTimeZone(string timeZone)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(timeZone);
        Definition.TimeZone = timeZone;
        return this;
    }

    /// <summary>Blocks these days of the week.</summary>
    public CalendarBuilder On(params DayOfWeek[] days)
    {
        ArgumentNullException.ThrowIfNull(days);
        Definition.Days.UnionWith(days);
        return this;
    }

    /// <summary>Blocks these dates.</summary>
    public CalendarBuilder On(params DateOnly[] dates)
    {
        ArgumentNullException.ThrowIfNull(dates);
        Definition.Dates.UnionWith(dates);
        return this;
    }

    /// <summary>Blocks this date every year, for example December 25.</summary>
    public CalendarBuilder EveryYearOn(int month, int day)
    {
        _ = new DateOnly(2000, month, day); // throws for an invalid month or day (2000 is a leap year, so February 29 is allowed)
        Definition.YearlyDates.Add((month, day));
        return this;
    }

    /// <summary>Blocks the daily window [<paramref name="from"/>, <paramref name="to"/>); it crosses midnight when <paramref name="to"/> is earlier. Equal times fail the start.</summary>
    public CalendarBuilder Between(TimeOnly from, TimeOnly to)
    {
        Definition.Windows.Add((from, to));
        return this;
    }

    /// <summary>Blocks the dates a holiday provider returns, asked once per year and calendar in a scheduler cycle or an enqueue call.</summary>
    public CalendarBuilder Holidays(Func<IServiceProvider, IHolidayProvider> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Definition.Providers.Add(provider);
        return this;
    }

    /// <summary>These dates are never blocked, whatever the rules above (a working Saturday).</summary>
    public CalendarBuilder Except(params DateOnly[] dates)
    {
        ArgumentNullException.ThrowIfNull(dates);
        Definition.Exceptions.UnionWith(dates);
        return this;
    }
}

/// <summary>Supplies the holidays of a calendar (<see cref="CalendarBuilder.Holidays"/>), for example from a public-holiday API.</summary>
public interface IHolidayProvider
{
    /// <summary>The holidays of <paramref name="year"/>.</summary>
    ValueTask<IReadOnlyCollection<DateOnly>> GetHolidaysAsync(int year, CancellationToken cancellationToken);
}

/// <summary>The JSON of <see cref="RecurringSchedule"/>, shared by storage, MCP and HTTP: camelCase, unknown members refused (NativeAOT-safe).</summary>
[JsonSerializable(typeof(RecurringSchedule))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
internal sealed partial class RecurringScheduleJsonContext : JsonSerializerContext;
