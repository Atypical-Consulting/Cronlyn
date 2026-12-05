using System.Globalization;

namespace Cronlyn.Engine;

/// <summary>The dates on which a recurring job does not run (<see cref="JobBuilderExtensions.SkipOn{T}(T, DateOnly[])"/>, <see cref="JobBuilderExtensions.SkipOn{T}(T, string)"/>).</summary>
internal static class Holidays
{
    /// <summary>The job metadata key of a skipped occurrence's reason.</summary>
    public const string SkipReasonKey = "cronlyn.skip_reason";

    /// <summary>Fails the start when a job skips the dates of a calendar that was never added.</summary>
    public static void Validate(CronlynBuilder options, JobRegistry registry)
    {
        foreach (var job in registry.All)
        {
            if (job.Options.SkipCalendars.FirstOrDefault(c => !options.Calendars.ContainsKey(c)) is { } unknown)
            {
                throw new InvalidOperationException(
                    $"Job '{job.Name}' skips the dates of calendar '{unknown}', which is not added. Call cronlyn.AddCalendar(\"{unknown}\", dates).");
            }
        }
    }

    /// <summary>Why the occurrence is skipped, or null when the job runs on its date (the local date in <paramref name="timeZone"/>).</summary>
    public static string? ReasonFor(CronlynBuilder options, JobDefinition job, DateTimeOffset occurrence, string? timeZone)
    {
        if (job.Options.SkipDates.Count == 0 && job.Options.SkipCalendars.Count == 0)
        {
            return null;
        }

        var zone = timeZone is null ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(occurrence, zone).DateTime);
        var day = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (job.Options.SkipDates.Contains(date))
        {
            return $"holiday {day}";
        }

        return job.Options.SkipCalendars.FirstOrDefault(c => options.Calendars.TryGetValue(c, out var dates) && dates.Contains(date)) is { } calendar
            ? $"holiday {day} in calendar '{calendar}'"
            : null;
    }
}
