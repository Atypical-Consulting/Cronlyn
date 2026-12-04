using Cronlyn.Specs.Steps.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Cronlyn.Storage.Tests;

/// <summary>The EF Core storage is scoped (it uses the scope's DbContext): no singleton may capture it.</summary>
public sealed class ServiceLifetimeTests
{
    [Fact]
    public void Cronlyn_with_EF_Core_storage_passes_the_scope_validation_of_the_Development_environment()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<CronlynTestDbContext>(o => o.UseSqlite("Data Source=:memory:"));
        services.AddCronlyn(cronlyn => cronlyn.UseEntityFrameworkCore<CronlynTestDbContext>());

        // What WebApplication.CreateBuilder does in Development: a singleton that consumes IJobStorage fails here.
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<IFailureExplainer>().ShouldNotBeNull();
    }
}
