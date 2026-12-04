using Aspire.Hosting.ApplicationModel;

// In Aspire.Hosting, like Aspire's own integrations: the method shows up in an AppHost without a using.
namespace Aspire.Hosting;

/// <summary>Links a project's Cronlyn dashboard from the Aspire dashboard (<c>WithCronlynDashboard</c>).</summary>
public static class CronlynResourceBuilderExtensions
{
    /// <summary>
    /// Adds a "Cronlyn dashboard" link to the resource in the Aspire dashboard, for each of its HTTP and HTTPS endpoints: the endpoint's address
    /// followed by <paramref name="path"/>, the path the app passes to <c>MapCronlynDashboard</c> (<c>/cronlyn</c> by default).
    /// </summary>
    public static IResourceBuilder<T> WithCronlynDashboard<T>(this IResourceBuilder<T> builder, string path = "/cronlyn")
        where T : IResourceWithEndpoints
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var relative = "/" + path.Trim('/');
        return builder.WithUrls(context =>
        {
            foreach (var url in context.Urls.Where(u => u.Endpoint is { IsHttp: true } or { IsHttps: true }).ToList())
            {
                context.Urls.Add(new ResourceUrlAnnotation { Url = url.Url.TrimEnd('/') + relative, DisplayText = "Cronlyn dashboard", Endpoint = url.Endpoint });
            }
        });
    }
}
