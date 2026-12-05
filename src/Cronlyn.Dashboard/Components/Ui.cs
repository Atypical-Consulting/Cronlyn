using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Humanizer;
using Microsoft.AspNetCore.Components;

namespace Cronlyn.Dashboard.Internal;

/// <summary>What every page shows the same way: state labels and glyphs, icons, times and durations, stack traces.</summary>
internal static partial class Ui
{
    private static readonly NumberFormatInfo SpaceGrouped = new() { NumberGroupSeparator = " " };

    /// <summary>A count as an operator reads it: as is below 1 000, then Humanizer's metric form with one decimal (<c>1.2k</c>), whatever the server's culture.</summary>
    public static string Metric(long value)
    {
        if (value is > -1000 and < 1000)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        // Rounded to the decimal shown first: ToMetric carries a rounded-up decimal into the wrong digit (9 999 read "9.10k", not "10.0k").
        var tenth = (long)Math.Pow(1000, (int)Math.Floor(Math.Log10(Math.Abs((double)value)) / 3)) / 10;
        var rounded = (long)Math.Round((decimal)value / tenth, MidpointRounding.AwayFromZero) * tenth;

        // ToMetric formats with the current culture: the dashboard always writes a point.
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            return rounded.ToMetric(decimals: 1);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    /// <summary>The exact value of a count shown in metric form, grouped by spaces (<c>1 200</c>), for its tooltip; null below 1 000, where the count is exact.</summary>
    public static string? Exact(long value) => value is > -1000 and < 1000 ? null : value.ToString("#,0", SpaceGrouped);

    /// <summary>A state as people read it: "Dead-lettered", not "DeadLettered". The enum name stays in data-state, filters and logs.</summary>
    public static string Label(JobState state) => state == JobState.DeadLettered ? "Dead-lettered" : state.ToString();

    /// <summary>"DeadLettered" → "s-dead-lettered", which takes --cr-state-dead-lettered from brand/tokens.css.</summary>
    public static string Css(JobState state) => "s-" + KebabCase().Replace(state.ToString(), "-$1").ToLowerInvariant();

    /// <summary>The Lucide glyph of each state (brand/BRAND.md, "Job states").</summary>
    public static string Glyph(JobState state) => state switch
    {
        JobState.Scheduled => "calendar-clock",
        JobState.Enqueued => "list-ordered",
        JobState.Running => "loader-circle",
        JobState.Succeeded => "circle-check",
        JobState.Skipped => "skip-forward",
        JobState.Expired => "hourglass",
        JobState.Cancelled => "ban",
        _ => "octagon-x",
    };

    /// <summary>A schedule as written: its cron expression, or its interval ("every 00:45:00").</summary>
    public static string Schedule(RecurringSchedule schedule)
        => schedule.Cron ?? $"every {schedule.Interval?.ToString("c", CultureInfo.InvariantCulture)}{(schedule.AfterCompletion ? " after completion" : "")}";

    /// <summary>A schedule in words ("Every day at 03:00"), from the core's parser; the schedule as written for a cron expression it cannot phrase.</summary>
    public static string Describe(IScheduleParser parser, RecurringSchedule schedule)
    {
        try
        {
            return parser.Describe(schedule);
        }
        catch (Exception exception) when (exception is ArgumentException or CronlynException or FormatException)
        {
            return Schedule(schedule);
        }
    }

    /// <summary>An instant as the local date and time of a schedule's zone ("Sat 5 Dec, 03:00"); in UTC without a zone or with one this machine does not know.</summary>
    public static string Local(DateTimeOffset time, string? timeZone)
    {
        var local = timeZone is not null && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone) ? TimeZoneInfo.ConvertTime(time, zone).DateTime : time.UtcDateTime;
        return local.ToString("ddd d MMM, HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>A schedule's time zone as a short name: "UTC" without one, else the last part of its IANA id ("Europe/Brussels" → "Brussels").</summary>
    public static string Zone(string? timeZone)
        => timeZone is null ? "UTC" : timeZone.Split('/')[^1].Replace('_', ' ');

    /// <summary>An estimated LLM amount as a tile shows it: 2 decimals, or up to 4 below 0.01 with trailing zeros cut ("0.31", "0.0042").</summary>
    public static string Amount(decimal amount)
        => amount.ToString(amount is > 0 and < 0.01m ? "0.00##" : "0.00", CultureInfo.InvariantCulture);

    /// <summary>An estimated LLM amount as the LLM usage page shows it: 4 decimals under 1 ("0.0090"), 2 from 1 up ("41.20"), "0" for zero, halves away from zero.</summary>
    public static string Money(decimal amount) => amount == 0
        ? "0"
        : Math.Round(amount, Math.Abs(amount) < 1 ? 4 : 2, MidpointRounding.AwayFromZero).ToString(Math.Abs(amount) < 1 ? "0.0000" : "0.00", CultureInfo.InvariantCulture);

    /// <summary>Where a recurring job comes from, as people read it.</summary>
    public static string Label(RecurringJobSource source) => source switch
    {
        RecurringJobSource.Code => "Declared in code",
        RecurringJobSource.Configuration => "From configuration",
        _ => "Added at runtime",
    };

    /// <summary>A Lucide icon, decorative: the control or text next to it carries the meaning.</summary>
    public static MarkupString Icon(string name)
        => new($"""<svg class="i i-{name}" viewBox="0 0 24 24" aria-hidden="true" focusable="false">{Icons[name]}</svg>""");

    /// <summary>An instant as a relative time ("3 min ago", "in 20 s"), with the UTC time on hover and in <c>datetime</c>.</summary>
    public static RenderFragment When(DateTimeOffset? time, DateTimeOffset now) => builder =>
    {
        if (time is not { } at)
        {
            return;
        }

        builder.OpenElement(0, "time");
        builder.AddAttribute(1, "datetime", at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        builder.AddAttribute(2, "title", Utc(at));
        builder.AddContent(3, Relative(at, now));
        builder.CloseElement();
    };

    public static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    public static string Relative(DateTimeOffset time, DateTimeOffset now)
    {
        var delta = now - time;
        var past = delta >= TimeSpan.Zero;
        var span = past ? delta : -delta;
        if (span < TimeSpan.FromSeconds(1))
        {
            return "now";
        }

        if (span >= TimeSpan.FromDays(7))
        {
            return time.UtcDateTime.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        }

        var text = Elapsed(span);
        return past ? $"{text} ago" : $"in {text}";
    }

    /// <summary>
    /// A time span as people say it: seconds only while they matter (under a minute), minutes only under a day: "32 min", not "32 min 6 s".
    /// </summary>
    public static string Elapsed(TimeSpan span) => span switch
    {
        { TotalMinutes: < 1 } => $"{(int)span.TotalSeconds} s",
        { TotalHours: < 1 } => $"{span.Minutes} min",
        { TotalDays: < 1 } => span.Minutes == 0 ? $"{span.Hours} h" : $"{span.Hours} h {span.Minutes} min",
        _ => span.Hours == 0 ? $"{(int)span.TotalDays} d" : $"{(int)span.TotalDays} d {span.Hours} h",
    };

    /// <summary>A duration in its two largest units: "850 ms", "4.2 s", "3 min 4 s", "2 h 5 min", "3 d 4 h".</summary>
    public static string Duration(TimeSpan span) => span switch
    {
        { TotalSeconds: < 1 } => $"{Math.Max(0, (int)span.TotalMilliseconds)} ms",
        { TotalSeconds: < 10 } => string.Create(CultureInfo.InvariantCulture, $"{Math.Floor(span.TotalSeconds * 10) / 10:0.0} s"),
        _ => Short(span),
    };

    /// <summary>How long an attempt ran: until it finished, or until now while it runs.</summary>
    public static string Duration(DateTimeOffset started, DateTimeOffset? finished, DateTimeOffset now) => Duration((finished ?? now) - started);

    /// <summary>How long an execution's last attempt ran, or has been running; null while it waits (before its first attempt, or between retries).</summary>
    public static string? Duration(JobExecution job, DateTimeOffset now) => job switch
    {
        { State: JobState.Running, StartedAt: { } started } => Duration(now - started),
        { StartedAt: { } started, FinishedAt: { } finished } => Duration(finished - started),
        _ => null,
    };

    private static string Short(TimeSpan span) => span switch
    {
        { TotalMinutes: < 1 } => $"{(int)span.TotalSeconds} s",
        { TotalHours: < 1 } => span.Seconds == 0 ? $"{span.Minutes} min" : $"{span.Minutes} min {span.Seconds} s",
        { TotalDays: < 1 } => span.Minutes == 0 ? $"{span.Hours} h" : $"{span.Hours} h {span.Minutes} min",
        _ => span.Hours == 0 ? $"{(int)span.TotalDays} d" : $"{(int)span.TotalDays} d {span.Hours} h",
    };

    /// <summary>
    /// A stack trace without the build machine's absolute paths: "in /home/ci/src/Shop/Billing/Invoices.cs:line 42" becomes
    /// "in …/Billing/Invoices.cs:line 42". The full text is one click away (see the execution page).
    /// </summary>
    public static string ShortPaths(string text) => AbsolutePath().Replace(text, " in …/$1:line ");

    /// <summary>The first line of a multi-line text (an exception's "Type: message"), and the rest.</summary>
    public static (string Head, string? Tail) Split(string text)
    {
        var end = text.IndexOf('\n', StringComparison.Ordinal);
        return end < 0 ? (text, null) : (text[..end].TrimEnd('\r'), text[(end + 1)..]);
    }

    [SuppressMessage("Security", "MA0009:Regular expressions should not be vulnerable to Denial of Service attacks", Justification = "Linear patterns over enum names and stack-trace lines; a match timeout would throw while the page renders.")]
    [GeneratedRegex("(?<=[a-z])([A-Z])")]
    private static partial Regex KebabCase();

    [SuppressMessage("Security", "MA0009:Regular expressions should not be vulnerable to Denial of Service attacks", Justification = "Linear patterns over enum names and stack-trace lines; a match timeout would throw while the page renders.")]
    [GeneratedRegex(@" in (?:[A-Za-z]:)?[\\/](?:[^\\/\r\n:]+[\\/])*?([^\\/\r\n:]+[\\/][^\\/\r\n:]+):line ")]
    private static partial Regex AbsolutePath();

    // Lucide (ISC licence), https://lucide.dev: 24 px grid; stroke, caps and joins are set in cronlyn.css.
    private static readonly Dictionary<string, string> Icons = new(StringComparer.Ordinal)
    {
        ["calendar-clock"] = """<path d="M21 7.5V6a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h3.5"/><path d="M16 2v4"/><path d="M8 2v4"/><path d="M3 10h5"/><path d="M17.5 17.5 16 16.3V14"/><circle cx="16" cy="16" r="6"/>""",
        ["list-ordered"] = """<path d="M10 12h11"/><path d="M10 18h11"/><path d="M10 6h11"/><path d="M4 10h2"/><path d="M4 6h1v4"/><path d="M6 18H4c0-1 2-2 2-3s-1-1.5-2-1"/>""",
        ["loader-circle"] = """<path d="M21 12a9 9 0 1 1-6.219-8.56"/>""",
        ["circle-check"] = """<circle cx="12" cy="12" r="10"/><path d="m9 12 2 2 4-4"/>""",
        ["skip-forward"] = """<polygon points="5 4 15 12 5 20 5 4"/><line x1="19" x2="19" y1="5" y2="19"/>""",
        ["hourglass"] = """<path d="M5 22h14"/><path d="M5 2h14"/><path d="M17 22v-4.172a2 2 0 0 0-.586-1.414L12 12l-4.414 4.414A2 2 0 0 0 7 17.828V22"/><path d="M7 2v4.172a2 2 0 0 0 .586 1.414L12 12l4.414-4.414A2 2 0 0 0 17 6.172V2"/>""",
        ["ban"] = """<circle cx="12" cy="12" r="10"/><path d="m4.9 4.9 14.2 14.2"/>""",
        ["octagon-x"] = """<path d="m15 9-6 6"/><path d="M2.586 16.726A2 2 0 0 1 2 15.312V8.688a2 2 0 0 1 .586-1.414l4.688-4.688A2 2 0 0 1 8.688 2h6.624a2 2 0 0 1 1.414.586l4.688 4.688A2 2 0 0 1 22 8.688v6.624a2 2 0 0 1-.586 1.414l-4.688 4.688a2 2 0 0 1-1.414.586H8.688a2 2 0 0 1-1.414-.586z"/><path d="m9 9 6 6"/>""",
        ["rotate-ccw"] = """<path d="M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8"/><path d="M3 3v5h5"/>""",
        ["circle-stop"] = """<circle cx="12" cy="12" r="10"/><rect x="9" y="9" width="6" height="6" rx="1"/>""",
        ["trash-2"] = """<path d="M3 6h18"/><path d="M19 6v14c0 1-1 2-2 2H7c-1 0-2-1-2-2V6"/><path d="M8 6V4c0-1 1-2 2-2h4c1 0 2 1 2 2v2"/><line x1="10" x2="10" y1="11" y2="17"/><line x1="14" x2="14" y1="11" y2="17"/>""",
        ["play"] = """<polygon points="6 3 20 12 6 21 6 3"/>""",
        ["pause"] = """<rect x="14" y="4" width="4" height="16" rx="1"/><rect x="6" y="4" width="4" height="16" rx="1"/>""",
        ["scan-search"] = """<path d="M3 7V5a2 2 0 0 1 2-2h2"/><path d="M17 3h2a2 2 0 0 1 2 2v2"/><path d="M21 17v2a2 2 0 0 1-2 2h-2"/><path d="M7 21H5a2 2 0 0 1-2-2v-2"/><circle cx="12" cy="12" r="3"/><path d="m16 16-1.9-1.9"/>""",
        ["check"] = """<path d="M20 6 9 17l-5-5"/>""",
        ["x"] = """<path d="M18 6 6 18"/><path d="m6 6 12 12"/>""",
        ["sun"] = """<circle cx="12" cy="12" r="4"/><path d="M12 2v2"/><path d="M12 20v2"/><path d="m4.93 4.93 1.41 1.41"/><path d="m17.66 17.66 1.41 1.41"/><path d="M2 12h2"/><path d="M20 12h2"/><path d="m6.34 17.66-1.41 1.41"/><path d="m19.07 4.93-1.41 1.41"/>""",
        ["moon"] = """<path d="M12 3a6 6 0 0 0 9 9 9 9 0 1 1-9-9Z"/>""",
        ["chevron-right"] = """<path d="m9 18 6-6-6-6"/>""",
        ["triangle-alert"] = """<path d="m21.73 18-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3"/><path d="M12 9v4"/><path d="M12 17h.01"/>""",
        ["circle-x"] = """<circle cx="12" cy="12" r="10"/><path d="m15 9-6 6"/><path d="m9 9 6 6"/>""",
        ["search"] = """<circle cx="11" cy="11" r="8"/><path d="m21 21-4.3-4.3"/>""",
        ["coins"] = """<circle cx="8" cy="8" r="6"/><path d="M18.09 10.37A6 6 0 1 1 10.34 18"/><path d="M7 6h1v4"/><path d="m16.71 13.88.7.71-2.82 2.82"/>""",
        ["message-square-text"] = """<path d="M21 15a2 2 0 0 1-2 2H7l-4 4V5a2 2 0 0 1 2-2h14a2 2 0 0 1 2 2z"/><path d="M13 8H7"/><path d="M17 12H7"/>""",
        ["text"] = """<path d="M15 18H3"/><path d="M17 6H3"/><path d="M21 12H3"/>""",
        ["gauge"] = """<path d="m12 14 4-4"/><path d="M3.34 19a10 10 0 1 1 17.32 0"/>""",
        ["arrow-right"] = """<path d="M5 12h14"/><path d="m12 5 7 7-7 7"/>""",
        ["layout-dashboard"] = """<rect width="7" height="9" x="3" y="3" rx="1"/><rect width="7" height="5" x="14" y="3" rx="1"/><rect width="7" height="9" x="14" y="12" rx="1"/><rect width="7" height="5" x="3" y="16" rx="1"/>""",
        ["list"] = """<path d="M3 12h.01"/><path d="M3 18h.01"/><path d="M3 6h.01"/><path d="M8 12h13"/><path d="M8 18h13"/><path d="M8 6h13"/>""",
        ["rows-3"] = """<rect width="18" height="18" x="3" y="3" rx="2"/><path d="M21 9H3"/><path d="M21 15H3"/>""",
        ["bell"] = """<path d="M10.268 21a2 2 0 0 0 3.464 0"/><path d="M3.262 15.326A1 1 0 0 0 4 17h16a1 1 0 0 0 .74-1.673C19.41 13.956 18 12.499 18 8A6 6 0 0 0 6 8c0 4.499-1.411 5.956-2.738 7.326"/>""",
        ["bell-off"] = """<path d="M10.268 21a2 2 0 0 0 3.464 0"/><path d="M17 17H4a1 1 0 0 1-.74-1.673C4.59 13.956 6 12.499 6 8a6 6 0 0 1 .258-1.742"/><path d="m2 2 20 20"/><path d="M8.668 3.01A6 6 0 0 1 18 8c0 2.687.77 4.653 1.707 6.05"/>""",
        ["send"] = """<path d="M14.536 21.686a.5.5 0 0 0 .937-.024l6.5-19a.496.496 0 0 0-.635-.635l-19 6.5a.5.5 0 0 0-.024.937l7.93 3.18a2 2 0 0 1 1.112 1.11z"/><path d="m21.854 2.147-10.94 10.939"/>""",
        ["user-check"] = """<path d="m16 11 2 2 4-4"/><path d="M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/>""",
        ["scroll-text"] = """<path d="M15 12h-5"/><path d="M15 8h-5"/><path d="M19 17V5a2 2 0 0 0-2-2H4"/><path d="M8 21h12a2 2 0 0 0 2-2v-1a1 1 0 0 0-1-1H11a1 1 0 0 0-1 1v1a2 2 0 1 1-4 0V5a2 2 0 1 0-4 0v2a1 1 0 0 0 1 1h3"/>""",
        ["menu"] = """<line x1="4" x2="20" y1="12" y2="12"/><line x1="4" x2="20" y1="6" y2="6"/><line x1="4" x2="20" y1="18" y2="18"/>""",
        ["eye"] = """<path d="M2.062 12.348a1 1 0 0 1 0-.696 10.75 10.75 0 0 1 19.876 0 1 1 0 0 1 0 .696 10.75 10.75 0 0 1-19.876 0"/><circle cx="12" cy="12" r="3"/>""",
        ["refresh-cw"] = """<path d="M3 12a9 9 0 0 1 9-9 9.75 9.75 0 0 1 6.74 2.74L21 8"/><path d="M21 3v5h-5"/><path d="M21 12a9 9 0 0 1-9 9 9.75 9.75 0 0 1-6.74-2.74L3 16"/><path d="M8 16H3v5"/>""",
        ["square-terminal"] = """<path d="m7 11 2-2-2-2"/><path d="M11 13h4"/><rect width="18" height="18" x="3" y="3" rx="2" ry="2"/>""",
        ["clock"] = """<circle cx="12" cy="12" r="10"/><path d="M12 6v6l4 2"/>""",
        ["history"] = """<path d="M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8"/><path d="M3 3v5h5"/><path d="M12 7v5l4 2"/>""",
        ["ellipsis"] = """<circle cx="12" cy="12" r="1"/><circle cx="19" cy="12" r="1"/><circle cx="5" cy="12" r="1"/>""",
        ["server"] = """<rect width="20" height="8" x="2" y="2" rx="2" ry="2"/><rect width="20" height="8" x="2" y="14" rx="2" ry="2"/><line x1="6" x2="6.01" y1="6" y2="6"/><line x1="6" x2="6.01" y1="18" y2="18"/>""",
        ["activity"] = """<path d="M22 12h-2.48a2 2 0 0 0-1.93 1.46l-2.35 8.36a.25.25 0 0 1-.48 0L9.24 2.18a.25.25 0 0 0-.48 0l-2.35 8.36A2 2 0 0 1 4.49 12H2"/>""",
        ["unplug"] = """<path d="m19 5 3-3"/><path d="m2 22 3-3"/><path d="M6.3 20.3a2.4 2.4 0 0 0 3.4 0L12 18l-6-6-2.3 2.3a2.4 2.4 0 0 0 0 3.4Z"/><path d="M7.5 13.5 10 11"/><path d="M10.5 16.5 13 14"/><path d="m12 6 6 6 2.3-2.3a2.4 2.4 0 0 0 0-3.4l-2.6-2.6a2.4 2.4 0 0 0-3.4 0Z"/>""",
        ["factory"] = """<path d="M2 20a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2V8l-7 5V8l-7 5V4a2 2 0 0 0-2-2H4a2 2 0 0 0-2 2Z"/><path d="M17 18h1"/><path d="M12 18h1"/><path d="M7 18h1"/>""",
        ["rotate-cw"] = """<path d="M21 12a9 9 0 1 1-9-9c2.52 0 4.93 1 6.74 2.74L21 8"/><path d="M21 3v5h-5"/>""",
        ["zoom-in"] = """<circle cx="11" cy="11" r="8"/><line x1="21" x2="16.65" y1="21" y2="16.65"/><line x1="11" x2="11" y1="8" y2="14"/><line x1="8" x2="14" y1="11" y2="11"/>""",
        ["zoom-out"] = """<circle cx="11" cy="11" r="8"/><line x1="21" x2="16.65" y1="21" y2="16.65"/><line x1="8" x2="14" y1="11" y2="11"/>""",
        ["locate-fixed"] = """<line x1="2" x2="5" y1="12" y2="12"/><line x1="19" x2="22" y1="12" y2="12"/><line x1="12" x2="12" y1="2" y2="5"/><line x1="12" x2="12" y1="19" y2="22"/><circle cx="12" cy="12" r="7"/><circle cx="12" cy="12" r="3"/>""",
        ["maximize-2"] = """<polyline points="15 3 21 3 21 9"/><polyline points="9 21 3 21 3 15"/><line x1="21" x2="14" y1="3" y2="10"/><line x1="3" x2="10" y1="21" y2="14"/>""",
    };
}
