using Microsoft.AspNetCore.Components;

namespace Cronlyn.Dashboard.Components;

/// <summary>
/// The only routable component, so that MapRazorComponents maps one catch-all endpoint below the dashboard's path.
/// It is never rendered: <see cref="App"/> renders <see cref="DashboardRouter"/>, which picks the page.
/// </summary>
[Route("/{*path}")]
public sealed class DashboardEndpoint : ComponentBase
{
}
