using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.Shared;

/// <summary>Startup errors of the <c>Map*</c> entry points: a missing registration names the call that is missing.</summary>
[Binding]
public sealed class StartupSteps(CronlynTestContext context)
{
    private bool _addCronlyn;
    private readonly HashSet<string> _features = [];
    private Exception? _error;

    [Given(@"^an application that calls AddCronlyn without (AddDashboard|AddMcp)$")]
    public void GivenAnApplicationWithout(string feature)
    {
        _addCronlyn = true;
        _features.UnionWith(["AddDashboard", "AddMcp"]);
        _features.Remove(feature);
    }

    [Given(@"^an application that does not call AddCronlyn$")]
    public void GivenAnApplicationWithoutCronlyn() => _addCronlyn = false;

    [When(@"^it calls app\.(MapCronlynDashboard|MapCronlynMcp)\(\)$")]
    public async Task WhenItCallsMap(string method)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        if (_addCronlyn)
        {
            builder.Services.AddCronlyn(cronlyn =>
            {
                cronlyn.UseInMemory();
                if (_features.Contains("AddDashboard"))
                {
                    cronlyn.AddDashboard();
                }

                if (_features.Contains("AddMcp"))
                {
                    cronlyn.AddMcp();
                }
            });
        }

        await using var app = builder.Build();
        _error = Should.Throw<InvalidOperationException>(() => _ = method == "MapCronlynDashboard" ? app.MapCronlynDashboard() : app.MapCronlynMcp());
    }

    [Then(@"^startup fails with ""(.*)""$")]
    public void ThenStartupFailsWith(string message) => (_error ?? context.LastException).ShouldNotBeNull().Message.ShouldBe(message);
}
