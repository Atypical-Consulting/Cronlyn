using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// Dashboard.feature, "Link the dashboard from the Aspire dashboard": a real AppHost model (not started), whose URL callbacks run as Aspire runs
/// them once the endpoints are allocated, with the endpoints' own URLs.
/// </summary>
[Binding]
public sealed class AspireSteps
{
    private IDistributedApplicationBuilder? _appHost;
    private IResourceBuilder<ExecutableResource>? _resource;
    private readonly List<string> _endpointUrls = [];

    [Given(@"^an Aspire AppHost with a resource ""([^""]+)"" listening on ""([^""]+)"" and ""([^""]+)""$")]
    public void GivenAnAspireAppHost(string name, string http, string https)
    {
        _appHost = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        _resource = _appHost.AddExecutable(name, "dotnet", ".")
            .WithHttpEndpoint(port: new Uri(http).Port, name: "http")
            .WithHttpsEndpoint(port: new Uri(https).Port, name: "https");
        _endpointUrls.AddRange([http, https]);
    }

    [When(@"^the AppHost calls WithCronlynDashboard\(\) on ""([^""]+)""$")]
    public void WhenTheAppHostCallsWithCronlynDashboard(string name)
    {
        _resource!.Resource.Name.ShouldBe(name);
        _resource.WithCronlynDashboard();
    }

    [Then(@"^the Aspire dashboard links ""([^""]+)"" to ""([^""]+)"" and ""([^""]+)"" on ""([^""]+)""$")]
    public async Task ThenTheAspireDashboardLinks(string text, string httpUrl, string httpsUrl, string name)
    {
        var resource = _resource!.Resource;
        resource.Name.ShouldBe(name);
        var urls = new List<ResourceUrlAnnotation>
        {
            new() { Url = _endpointUrls[0], Endpoint = _resource.GetEndpoint("http") },
            new() { Url = _endpointUrls[1], Endpoint = _resource.GetEndpoint("https") },
        };
        var context = new ResourceUrlsCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, urls);
        foreach (var callback in resource.Annotations.OfType<ResourceUrlsCallbackAnnotation>())
        {
            await callback.Callback(context);
        }

        urls.Where(u => u.DisplayText == text).Select(u => u.Url).ShouldBe([httpUrl, httpsUrl]);
    }
}
