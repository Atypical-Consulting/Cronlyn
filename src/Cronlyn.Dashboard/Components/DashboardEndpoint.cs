using Microsoft.AspNetCore.Components;

namespace Cronlyn.Dashboard.Internal;

/// <summary>
/// The only routable component, so that MapRazorComponents maps one catch-all endpoint below the dashboard's path.
/// It is never rendered: <see cref="App"/> renders <see cref="DashboardRouter"/>, which picks the page.
/// </summary>
[Route("/{*path}")]
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed class DashboardEndpoint : ComponentBase
{
}
