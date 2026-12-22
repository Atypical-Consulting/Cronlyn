using System.Text.Json;

namespace Cronlyn.Dashboard;

/// <summary>
/// Where the dashboard is mapped and how it takes its host's look, set in <c>app.MapCronlynDashboard(o => ...)</c>. Who may use it comes
/// from <c>cronlyn.AddSecurity(...)</c>.
/// </summary>
public sealed class CronlynDashboardOptions
{
    /// <summary>The path the dashboard is mapped at: <c>/cronlyn</c> by default.</summary>
    public string Path { get; set; } = "/cronlyn";

    /// <summary>
    /// Addresses of the stylesheets linked after the dashboard's own, in order, to override its <c>--cr-*</c> tokens. A relative address is
    /// resolved from the dashboard's path.
    /// </summary>
    public IList<string> Stylesheets { get; } = [];

    /// <summary>
    /// The <c>localStorage</c> key the host keeps the name of its theme under, on the same origin. When set, the dashboard opens in the host's
    /// theme and shows no theme toggle; <see langword="null"/> (the default) or empty keeps the dashboard's own toggle.
    /// </summary>
    public string? ThemeStorageKey { get; set; }

    /// <summary>
    /// Whether each of the host's theme names is light or dark, <c>light</c> and <c>dark</c> included from the start. A stored name that is not
    /// here follows the system setting. Used only with <see cref="ThemeStorageKey"/>.
    /// </summary>
    public IDictionary<string, CronlynDashboardTheme> ThemeMap { get; } = new Dictionary<string, CronlynDashboardTheme>(StringComparer.Ordinal)
    {
        ["light"] = CronlynDashboardTheme.Light,
        ["dark"] = CronlynDashboardTheme.Dark,
    };

    /// <summary>True when the host owns the theme.</summary>
    internal bool FollowsHostTheme => !string.IsNullOrEmpty(ThemeStorageKey);

    /// <summary><see cref="ThemeMap"/> as the JSON object cronlyn.js reads: <c>{"acme":"light"}</c>.</summary>
    internal string ThemeMapJson => JsonSerializer.Serialize(ThemeMap.ToDictionary(t => t.Key, t => t.Value == CronlynDashboardTheme.Dark ? "dark" : "light", StringComparer.Ordinal));
}
