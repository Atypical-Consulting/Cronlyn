using System.Security.Claims;
using System.Text.Encodings.Web;
using Bunit;
using Bunit.Rendering;
using Bunit.TestDoubles;
using Cronlyn.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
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
    public const string Operator = "operator@example.com";

    private readonly List<IDisposable> _disposables = [];
    private BunitContext? _bunit;
    private WebApplication? _app;

    /// <summary>Users in the role <c>viewer</c> get <paramref name="viewer"/>, users in the role <c>admin</c> every permission.</summary>
    public void UseViewerAndAdmin(CronlynPermissions viewer)
        => context.ConfigureSecurity(s => s.MapRole("viewer", viewer).MapRole("admin", CronlynPermissions.All));

    /// <summary>The page the When step rendered with bUnit.</summary>
    public IRenderedComponent<ContainerFragment>? Page { get; set; }

    public HttpResponseMessage? Response { get; set; }

    /// <summary>The bUnit user (<see cref="Operator"/>): set its roles to test the approver role.</summary>
    public BunitAuthorizationContext? Authorization { get; private set; }

    public string? Html { get; set; }

    /// <summary>The options the app maps the dashboard with; null calls <c>MapCronlynDashboard()</c>. Set it before the first request.</summary>
    public Action<Cronlyn.Dashboard.CronlynDashboardOptions>? Configure { get; set; }

    /// <summary>The path the app maps the dashboard at with <c>MapCronlynDashboard(path)</c>, without options. Set it before the first request.</summary>
    public string? PathAlone { get; set; }

    /// <summary>
    /// The dashboard's components, as an operator, on the first node's services (its storage, its scheduler, its security and the
    /// scope's <see cref="CronlynActor"/>, which the scheduler writes to the audit log). Without security configured, the operator can
    /// change jobs, as a local request can.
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
        SceneModule = bunit.JSInterop.SetupModule(ScenePath);
        SceneModule.Mode = JSRuntimeMode.Loose;
        SetupMount();
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<IJobStorage>());
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<IJobScheduler>());
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<CronlynActor>());
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<IFailureExplainer>());
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<SecretRedactor>());
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<CronlynAuthorization>());
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<JobRegistry>());
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<CronlynBuilder>()); // the alert channels
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<AlertService>()); // posts through the node's (fake) transport, audits with the scope's actor
        bunit.Services.AddSingleton(scope.ServiceProvider.GetRequiredService<IScheduleParser>());
        bunit.Services.AddSingleton<TimeProvider>(context.Clock);
        bunit.Services.AddCronlynDashboardComponents();
        var authorization = Authorization = bunit.AddAuthorization();
        authorization.SetAuthorized(Operator);
        bunit.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true)); // as in the live circuit: the top bar reads "Live"
        return _bunit = bunit;
    }

    /// <summary>The factory floor's module, as the scene imports it.</summary>
    public const string ScenePath = "./_content/Cronlyn.Dashboard/scene/scene.js";

    private (bool Webgl, bool ReducedMotion) _sceneMount = (true, false);

    /// <summary>The fake scene module: its <c>mount</c> answers <see cref="SceneMount"/>; <c>update</c> and <c>view</c> are recorded.</summary>
    public BunitJSModuleInterop? SceneModule { get; private set; }

    /// <summary>What the fake <c>mount</c> of the scene module reports: WebGL and reduced motion. Set it before the page opens.</summary>
    public (bool Webgl, bool ReducedMotion) SceneMount
    {
        get => _sceneMount;
        set
        {
            _sceneMount = value;
            SetupMount();
        }
    }

    /// <summary>Whether the fake <c>mount</c> reports a hidden host, as the overview's scene is on a phone. Set it before the page opens.</summary>
    public bool SceneHidden
    {
        get;
        set
        {
            field = value;
            SetupMount();
        }
    }

    private bool _sceneFails;

    /// <summary>Makes the fake <c>mount</c> throw, as a module that fails to start does in the browser. Set it before the page opens.</summary>
    public void FailSceneMount()
    {
        _sceneFails = true;
        SetupMount();
    }

    private void SetupMount()
    {
        var mount = SceneModule?.Setup<Cronlyn.Dashboard.Internal.Scene.SceneSupport?>("mount", _ => true);
        if (_sceneFails)
        {
            mount?.SetException(new Microsoft.JSInterop.JSException("The scene could not start."));
        }
        else
        {
            mount?.SetResult(new(_sceneMount.Webgl, _sceneMount.ReducedMotion, SceneHidden));
        }
    }

    /// <summary>Every frame the scene passed to the module's <c>update</c>, as the JSON the browser receives.</summary>
    public IReadOnlyList<System.Text.Json.JsonElement> SceneFrames
        => SceneModule is null
            ? []
            : [.. SceneModule.Invocations.Where(i => i.Identifier == "update")
                .Select(i => System.Text.Json.JsonSerializer.SerializeToElement(i.Arguments[1], System.Text.Json.JsonSerializerOptions.Web))];

    /// <summary>The last frame passed to <c>update</c>.</summary>
    public System.Text.Json.JsonElement? LastSceneFrame => SceneFrames is [.., var last] ? last : null;

    /// <summary>Every move the camera toolbar asked the module's <c>view</c> for.</summary>
    public IReadOnlyList<string> SceneMoves
        => SceneModule is null ? [] : [.. SceneModule.Invocations.Where(i => i.Identifier == "view").Select(i => (string)i.Arguments[1]!)];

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
        var list = await RenderAsync<Cronlyn.Dashboard.Internal.Pages.ApprovalsPage>();
        var row = list.FindAll($"tr[data-approval-id='{id}']");
        row.Count.ShouldBe(1, $"Approval request {id} is not listed in the dashboard:\n{list.Markup}");
        (row[0].QuerySelector("a")?.GetAttribute("href")).ShouldBe(link);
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
        builder.Services.AddCronlynClient(cronlyn =>
        {
            cronlyn.UseInMemory();
            cronlyn.AddDashboard();
            context.ApplySecurity(cronlyn);
        });
        builder.Services.RemoveAll<IJobStorage>();
        builder.Services.AddSingleton<IJobStorage>(context.IsStarted ? context.JobStorage : context.SharedInMemoryStorage);
        builder.Services.AddAuthentication(TestUserHandler.Scheme).AddScheme<AuthenticationSchemeOptions, TestUserHandler>(TestUserHandler.Scheme, null);
        builder.Services.AddAuthorization();

        var app = builder.Build();
        _ = (Configure, PathAlone) switch
        {
            ({ } configure, _) => app.MapCronlynDashboard(configure),
            (_, { } path) => app.MapCronlynDashboard(path),
            _ => app.MapCronlynDashboard(),
        };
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
