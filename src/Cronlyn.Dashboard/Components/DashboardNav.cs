namespace Cronlyn.Dashboard.Internal;

/// <summary>
/// The dashboard's pages, in sidebar order: read by the sidebar, the phone tab bar (the first rows plus More) and the command palette.
/// A page lot adds its page here as one row (Factory floor after Overview, LLM usage after Dead letters, Workers after Queues).
/// </summary>
internal static class DashboardNav
{
    /// <summary>Each page's sidebar group, label, address relative to the dashboard's root, and Lucide glyph.</summary>
    public static readonly IReadOnlyList<(string Group, string Label, string Href, string Glyph)> Items =
    [
        ("Monitor", "Overview", "./", "layout-dashboard"),
        ("Monitor", "Runs", "runs", "list"),
        ("Monitor", "Dead letters", "dead-letters", "octagon-x"),
        ("Configure", "Schedules", "schedules", "calendar-clock"),
        ("Configure", "Queues", "queues", "rows-3"),
        ("Configure", "Workers", "workers", "server"),
        ("Configure", "Alerts", "alerts", "bell"),
        ("Govern", "Approvals", "approvals", "user-check"),
        ("Govern", "Audit log", "audit", "scroll-text"),
    ];

    /// <summary>The first segment of a page's path: empty for the Overview.</summary>
    public static string Section(string href) => href == "./" ? "" : href;
}
