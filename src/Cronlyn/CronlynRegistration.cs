using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn;

/// <summary>Startup checks of the <c>Map*</c> entry points, so a missing registration names the call that is missing.</summary>
internal static class CronlynRegistration
{
    /// <summary>Throws when <c>AddCronlyn</c> (or <c>AddCronlynClient</c>) was not called before <paramref name="method"/>.</summary>
    public static void EnsureRegistered(IServiceProvider services, string method)
    {
        if (services.GetService<CronlynAuthorization>() is null)
        {
            throw new InvalidOperationException($"Cronlyn is not registered: call builder.Services.AddCronlyn(...) before app.{method}().");
        }
    }
}
