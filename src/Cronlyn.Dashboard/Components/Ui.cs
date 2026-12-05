using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;

namespace Cronlyn.Dashboard.Internal;

/// <summary>What every page shows the same way: state labels and glyphs, icons, times and durations, stack traces.</summary>
internal static partial class Ui
{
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

        // Seconds only while they matter (under a minute), minutes only under a day: "32 min ago", not "32 min 6 s ago".
        var text = span switch
        {
            { TotalMinutes: < 1 } => $"{(int)span.TotalSeconds} s",
            { TotalHours: < 1 } => $"{span.Minutes} min",
            { TotalDays: < 1 } => span.Minutes == 0 ? $"{span.Hours} h" : $"{span.Hours} h {span.Minutes} min",
            _ => span.Hours == 0 ? $"{(int)span.TotalDays} d" : $"{(int)span.TotalDays} d {span.Hours} h",
        };
        return past ? $"{text} ago" : $"in {text}";
    }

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
        ["arrow-right"] = """<path d="M5 12h14"/><path d="m12 5 7 7-7 7"/>""",
        ["ellipsis"] = """<circle cx="12" cy="12" r="1"/><circle cx="19" cy="12" r="1"/><circle cx="5" cy="12" r="1"/>""",
    };
}
