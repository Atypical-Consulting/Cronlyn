using System.Security.Claims;
using System.Text.Encodings.Web;
using Bunit;
using Bunit.Rendering;
using Bunit.TestDoubles;
using Cronlyn.Dashboard;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cronlyn.Specs.Steps.Dashboard;

/// <summary>
/// Scenario state of the Dashboard feature (one per scenario, disposed by Reqnroll):
/// a bUnit context for components and live updates, and a TestServer app for authorization.
/// </summary>
public sealed class DashboardDriver(CronlynTestContext context) : IDisposable
{
    public const string AdminPolicy = "CronlynAdmin";
    public const string ViewerPolicy = "CronlynViewer";
    public const string Operator = "operator@example.com";

    private readonly List<IDisposable> _disposables = [];
    private BunitContext? _bunit;
    private WebApplication? _app;

    /// <summary>Applied to the dashboard options of the TestServer app.</summary>
    public Action<CronlynDashboardOptions> Configure { get; set; } = _ => { };

    /// <summary>The page the When step rendered with bUnit.</summary>
    public IRenderedComponent<ContainerFragment>? Page { get; set; }

    public HttpResponseMessage? Response { get; set; }

    /// <summary>The bUnit user (<see cref="Operator"/>): set its roles to test the approver role.</summary>
    public BunitAuthorizationContext? Authorization { get; private set; }

    public string? Html { get; set; }

    /// <summary>
    /// The dashboard's components, as an admin operator, on the first node's services (its storage, its scheduler and the
    /// scope's <see cref="CronlynActor"/>, which the scheduler writes to the audit log).
    /// </summary>
    public async Task<BunitContext> BunitAsync()
    {
        if (_bunit is not null)
        {
            return _bunit;
        }

        var node = await context.EnsureStartedAsync();
        var scope = node.Host.Services.CreateScope();
        _disposables.Add(scope);

        var bunit = new BunitContext();
        bunit.JSInterop.Mode = JSRuntimeMode.Loose;
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<IJobStorage>());
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<IJobScheduler>());
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<CronlynActor>());
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<IFailureExplainer>());
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<SecretRedactor>());
        bunit.Services.AddSingleton<TimeProvider>(context.Clock);
        bunit.Services.AddSingleton(new CronlynDashboardOptions { AdminPolicy = AdminPolicy, ViewerPolicy = ViewerPolicy });
        bunit.Services.AddCronlynDashboardComponents();
        var authorization = Authorization = bunit.AddAuthorization();
        authorization.SetAuthorized(Operator);
        authorization.SetPolicies(AdminPolicy, ViewerPolicy);
        return _bunit = bunit;
    }

    public async Task<IRenderedComponent<ContainerFragment>> RenderAsync<TPage>(params (string Name, object Value)[] parameters)
        where TPage : IComponent
    {
        var bunit = await BunitAsync();
        Page = bunit.Render(builder =>
        {
            builder.OpenComponent<TPage>(0);
            foreach (var (name, value) in parameters)
            {
                builder.AddComponentParameter(1, name, value);
            }

            builder.CloseComponent();
        });
        return Page;
    }

    /// <summary>Renders the dashboard's approval list and checks that it shows the request, linking to its page.</summary>
    public async Task AssertApprovalListedAsync(long id, string link)
    {
        var list = await RenderAsync<Cronlyn.Dashboard.Components.Pages.ApprovalsPage>();
        var row = list.FindAll($"tr[data-approval-id='{id}']");
        Assert.True(row.Count == 1, $"Approval request {id} is not listed in the dashboard:\n{list.Markup}");
        Assert.Equal(link, row[0].QuerySelector("a")?.GetAttribute("href"));
    }

    /// <summary>
    /// Lets the pages' one-second refresh timer fire (through the fake clock, the page is never re-rendered by the test)
    /// until <paramref name="assertion"/> passes.
    /// </summary>
    public void RefreshUntil(Action assertion)
    {
        var page = Page ?? throw new InvalidOperationException("No page is open.");
        for (var i = 0; ; i++)
        {
            context.Clock.Advance(TimeSpan.FromSeconds(1));
            try
            {
                page.WaitForAssertion(assertion, TimeSpan.FromSeconds(i < 10 ? 1 : 5));
                return;
            }
            catch (Exception) when (i < 10)
            {
                // The engine may store the change a moment after the step that caused it: refresh again.
            }
        }
    }

    /// <summary>A web app hosting the dashboard on a TestServer, pointing at the scenario's storage (a separate, client-mode app).</summary>
    public async Task<WebApplication> AppAsync()
    {
        if (_app is not null)
        {
            return _app;
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(context.Clock);
        builder.Services.AddCronlynClient(cronlyn => cronlyn.UseInMemory());
        builder.Services.RemoveAll<IJobStorage>();
        builder.Services.AddSingleton<IJobStorage>(context.IsStarted ? context.JobStorage : context.SharedInMemoryStorage);
        builder.Services.AddAuthentication(TestUserHandler.Scheme).AddScheme<AuthenticationSchemeOptions, TestUserHandler>(TestUserHandler.Scheme, null);
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AdminPolicy, policy => policy.RequireRole("admin"));
            options.AddPolicy(ViewerPolicy, policy => policy.RequireRole("viewer", "admin"));
        });
        builder.Services.AddCronlynDashboard();

        var app = builder.Build();
        app.MapCronlynDashboard(options => Configure(options));
        await app.StartAsync();
        return _app = app;
    }

    /// <summary>GET on the TestServer app as <paramref name="user"/> (<c>name;role,role</c>, or null for an anonymous user).</summary>
    public async Task<HttpResponseMessage> GetAsync(string path, string? user)
    {
        var client = (await AppAsync()).GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (user is not null)
        {
            request.Headers.Add(TestUserHandler.Header, user);
        }

        return await client.SendAsync(request);
    }

    public void Dispose()
    {
        _bunit?.Dispose();
        _app?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _disposables.ForEach(d => d.Dispose());
    }
}

/// <summary>Authenticates the user named in the <c>X-Test-User</c> header (<c>name;role,role</c>); no header means anonymous.</summary>
public sealed class TestUserHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public new const string Scheme = "Test";
    public const string Header = "X-Test-User";

    public static ClaimsPrincipal Principal(string user)
    {
        var parts = user.Split(';');
        var claims = new List<Claim> { new(ClaimTypes.Name, parts[0]) };
        claims.AddRange(parts.ElementAtOrDefault(1)?.Split(',').Select(role => new Claim(ClaimTypes.Role, role)) ?? []);
        return new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme));
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        => Task.FromResult(Request.Headers.TryGetValue(Header, out var user)
            ? AuthenticateResult.Success(new AuthenticationTicket(Principal(user.ToString()), Scheme))
            : AuthenticateResult.NoResult());
}
