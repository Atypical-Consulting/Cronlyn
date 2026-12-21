using Cronlyn.Dashboard;

namespace E2ESetup;

/// <summary>
/// A host that shows the dashboard in its own palette and theme, as an app built with DaisyBlazor would (theme names of its own under
/// <c>daisy-theme</c>). Only with <c>HostTheme</c> in the configuration; without it the dashboard is mapped as the template maps it.
/// </summary>
public static class HostTheme
{
    public static void MapDashboard(WebApplication app)
    {
        if (!app.Configuration.GetValue<bool>("HostTheme"))
        {
            app.MapCronlynDashboard();
            return;
        }

        app.MapGet("/css/host.css", () => Results.Text(
            """
            :root[data-theme="light"] { --cr-color-primary: #6D28D9; --cr-color-surface-raised: #FFFBEB; }
            :root[data-theme="dark"] { --cr-color-primary: #C4B5FD; --cr-color-surface-raised: #2E1065; }
            """,
            "text/css"));
        app.MapCronlynDashboard(o =>
        {
            o.Stylesheets.Add("/css/host.css");
            o.ThemeStorageKey = "daisy-theme";
            o.ThemeMap["acme"] = CronlynDashboardTheme.Light;
            o.ThemeMap["acme-dark"] = CronlynDashboardTheme.Dark;
        });
    }
}
