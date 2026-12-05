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

    private bool _useApi;

    [Given(@"^an application that calls AddCronlyn without (AddDashboard|AddMcp|AddApi)$")]
    public void GivenAnApplicationWithout(string feature)
    {
        _addCronlyn = true;
        _features.UnionWith(["AddDashboard", "AddMcp", "AddApi"]);
        _features.Remove(feature);
    }

    [Given(@"^a client application configured with AddCronlynClient and UseApi$")]
    public void GivenAClientApplicationWithUseApi() => _useApi = true;

    [Given(@"^an application that does not call AddCronlyn$")]
    public void GivenAnApplicationWithoutCronlyn() => _addCronlyn = false;

    [When(@"^it calls app\.(MapCronlynDashboard|MapCronlynMcp|MapCronlynApi|MapCronlynWebhooks)\(\)$")]
    public async Task WhenItCallsMap(string method)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        if (_useApi)
        {
            builder.Services.AddCronlynClient(cronlyn => cronlyn.UseApi(new Uri("https://jobs.example.com/cronlyn/api")));
        }
        else if (_addCronlyn)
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

                if (_features.Contains("AddApi"))
                {
                    cronlyn.AddApi();
                }
            });
        }

        await using var app = builder.Build();
        _error = Should.Throw<InvalidOperationException>(() => _ = method switch
        {
            "MapCronlynDashboard" => app.MapCronlynDashboard(),
            "MapCronlynMcp" => app.MapCronlynMcp(),
            "MapCronlynWebhooks" => app.MapCronlynWebhooks(),
            _ => app.MapCronlynApi(),
        });
    }

    [Then(@"^startup fails with ""(.*)""$")]
    public void ThenStartupFailsWith(string message) => (_error ?? context.LastException).ShouldNotBeNull().Message.ShouldBe(message);
}
