using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cronlyn.Specs.Steps.Docs;

namespace Cronlyn.Specs.Steps.Templates;

/// <summary>
/// ProjectScaffolding (owned by TEMPLATES). The src projects are packed into a local feed and Cronlyn.Templates is installed into an
/// isolated template hive, once per test run. Each scenario creates a project with <c>dotnet new</c> in a folder whose <c>nuget.config</c>
/// restores the Cronlyn packages from that feed into a packages folder of the run (the user's global folder is only a fallback for the
/// other packages), so a stale Cronlyn in the NuGet cache never hides the current source. Then it builds or runs the project.
/// </summary>
[Binding]
public sealed partial class ProjectScaffoldingSteps : IDisposable
{
    private const string ProjectName = "SampleWorker";
    private const string HeartbeatRegistration = """cronlyn.AddHeartbeatJob(job => job.RunOn("* * * * *"));""";
    private static readonly string[] SourcePackages = ["Cronlyn", "Cronlyn.EntityFrameworkCore", "Cronlyn.Redis", "Cronlyn.Dashboard", "Cronlyn.Api", "Cronlyn.Mcp", "Cronlyn.AI", "Cronlyn.Templates"];
    private static readonly Lazy<Task<Installation>> Installed = new(InstallAsync);
    private static readonly JsonDocumentOptions JsonWithComments = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private readonly List<string> _temporary = [];
    private readonly StringBuilder _output = new();
    private Installation _installation = null!;
    private string _project = "";
    private Process? _app;
    private HttpClient? _http;

    private sealed record Installation(string Feed, string Hive, string Packages, string TemplatesVersion)
    {
        public IEnumerable<string> Folders => [Feed, Hive, Packages];
    }

    [Given(@"^the ""Cronlyn.Templates"" package is installed$")]
    public async Task GivenThePackageIsInstalled() => _installation = await Installed.Value;

    [When(@"^I run ""dotnet ([^""]+)""$")]
    public async Task WhenIRun(string command)
    {
        if (_project.Length == 0)
        {
            // The project's parent folder holds the nuget.config, so the template's restore (a post action of dotnet new) uses the feed.
            var workspace = Temporary("cronlyn-new");
            await Dotnet.WriteLocalFeedNuGetConfigAsync(workspace, _installation.Feed, _installation.Packages);
            _project = Path.Combine(workspace, ProjectName);
            Directory.CreateDirectory(_project);
        }

        await Dotnet.RunAsync(_project, [.. command.Split(' ', StringSplitOptions.RemoveEmptyEntries), "--debug:custom-hive", _installation.Hive]);
    }

    [Then(@"^the project contains a sample job, SQLite storage, the dashboard and the MCP server$")]
    public void ThenTheProjectContainsTheSampleSetup()
    {
        var csproj = ProjectFile();
        foreach (var reference in new[] { "Cronlyn", "Cronlyn.EntityFrameworkCore", "Cronlyn.Dashboard", "Cronlyn.Mcp", "Microsoft.EntityFrameworkCore.Sqlite" })
        {
            csproj.ShouldContain($"Include=\"{reference}\"");
        }

        Code().Values.ShouldContain(c => c.Contains("[CronlynJob(", StringComparison.Ordinal));
        var program = Program();
        foreach (var call in new[] { "UseSqlite(", "UseEntityFrameworkCore<", "AddDashboard(", "MapCronlynDashboard(", "AddMcp(", "MapCronlynMcp(" })
        {
            program.ShouldContain(call);
        }
    }

    [Then(@"^the project references the Cronlyn packages at the version of the ""Cronlyn.Templates"" package$")]
    public void ThenTheCronlynPackagesHaveTheTemplatesVersion()
    {
        var versions = CronlynPackageReference().Matches(ProjectFile())
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        versions.Keys.ShouldBe(["Cronlyn", "Cronlyn.EntityFrameworkCore", "Cronlyn.Dashboard", "Cronlyn.Mcp"], ignoreOrder: true);
        versions.Values.ShouldAllBe(v => v == _installation.TemplatesVersion);
    }

    [Then(@"^the project references ""([^""]+)"" and stores jobs with ""([^""]+)""$")]
    public void ThenTheProjectReferencesAndStoresJobsWith(string package, string call)
    {
        ProjectFile().ShouldContain($"Include=\"{package}\"");
        Program().ShouldContain(call);
    }

    [Then(@"^the project does not reference ""([^""]+)""$")]
    public void ThenTheProjectDoesNotReference(string package) => ProjectFile().ShouldNotContain($"Include=\"{package}\"");

    [Then(@"^its connection string ""([^""]+)"" points at localhost$")]
    public void ThenItsConnectionStringPointsAtLocalhost(string name)
    {
        using var settings = AppSettings();
        settings.RootElement.GetProperty("ConnectionStrings").GetProperty(name).GetString().ShouldNotBeNull().ShouldContain("localhost");
    }

    [Then(@"^the project has no connection string$")]
    public void ThenTheProjectHasNoConnectionString()
    {
        using var settings = AppSettings();
        settings.RootElement.TryGetProperty("ConnectionStrings", out _).ShouldBeFalse();
    }

    [Then(@"^the project references ""([^""]+)"" and contains the LLM job ""([^""]+)""$")]
    public void ThenTheProjectContainsTheLlmJob(string package, string job)
    {
        ProjectFile().ShouldContain($"Include=\"{package}\"");
        var code = Code().Values.Single(c => c.Contains($"[CronlynJob(\"{job}\")]", StringComparison.Ordinal));
        code.ShouldContain(": LlmJob<");
        Program().ShouldContain("AddAI(");
    }

    [Then(@"^its ""([^""]+)"" configuration points at ""([^""]+)"" with no API key$")]
    public void ThenItsLlmConfigurationPointsAt(string section, string endpoint)
    {
        using var settings = AppSettings();
        var llm = settings.RootElement.GetProperty(section);
        llm.GetProperty("Endpoint").GetString().ShouldBe(endpoint);
        llm.TryGetProperty("ApiKey", out _).ShouldBeFalse();
    }

    [Then(@"^the file ""([^""]+)"" declares the (job|LLM job) ""([^""]+)"" in the namespace ""([^""]+)""$")]
    public void ThenTheFileDeclaresTheJob(string file, string kind, string job, string ns)
    {
        var code = File.ReadAllText(Path.Combine(_project, file));
        code.ShouldContain($"namespace {ns};");
        code.ShouldContain($"[CronlynJob(\"{job}\")]");
        if (kind == "LLM job")
        {
            code.ShouldContain(": LlmJob<");
            code.ShouldContain("TokenBudget");
        }
        else
        {
            code.ShouldContain(": IJob<");
            code.ShouldContain("cancellationToken.ThrowIfCancellationRequested()");
        }
    }

    [Then(@"^the project builds$")]
    public Task ThenTheProjectBuilds() => Dotnet.RunAsync(_project, "build", "--disable-build-servers", "-nodeReuse:false");

    [Then(@"^the project builds with ""(.+)"" added to AddCronlyn$")]
    public Task ThenTheProjectBuildsWith(string registration)
    {
        var path = Path.Combine(_project, "Program.cs");
        var program = File.ReadAllText(path);
        program.ShouldContain(HeartbeatRegistration);
        File.WriteAllText(path, program.Replace(HeartbeatRegistration, $"{HeartbeatRegistration}\n    {registration}", StringComparison.Ordinal));
        return ThenTheProjectBuilds();
    }

    [Then(@"^after ""dotnet run"" the dashboard answers local requests at ""([^""]+)""$")]
    public async Task ThenAfterDotnetRunTheDashboardAnswers(string path)
    {
        var http = await RunningAsync();
        using var response = await http.GetAsync(path);
        response.IsSuccessStatusCode.ShouldBeTrue($"GET {path} answered {response.StatusCode}.\n{Dotnet.Text(_output)}");
    }

    /// <summary>The page references the Blazor script, the script is served, and the circuit's hub accepts a connection.</summary>
    [Then(@"^the dashboard at ""([^""]+)"" is interactive: its Blazor script loads and a circuit can connect$")]
    public async Task ThenTheDashboardIsInteractive(string path)
    {
        var http = await RunningAsync();
        var page = await http.GetStringAsync(path);
        page.ShouldContain("_framework/blazor.web.js");
        page.ShouldContain($"<base href=\"{path}/\"");
        using var script = await http.GetAsync($"{path}/_framework/blazor.web.js");
        script.StatusCode.ShouldBe(HttpStatusCode.OK, Dotnet.Text(_output));
        using var negotiate = await http.PostAsync($"{path}/_blazor/negotiate?negotiateVersion=1", null);
        negotiate.StatusCode.ShouldBe(HttpStatusCode.OK, Dotnet.Text(_output));
        (await negotiate.Content.ReadAsStringAsync()).ShouldContain("connectionToken");
    }

    [Then(@"^(?:after ""dotnet run"" )?""([^""]+)"" asks MCP clients to authenticate$")]
    public async Task ThenAsksMcpClientsToAuthenticate(string path)
    {
        using var response = await PostMcpInitializeAsync(path);
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ShouldContain(h => h.Scheme == "Bearer");
    }

    [Then(@"^""([^""]+)"" is not an MCP endpoint$")]
    public async Task ThenIsNotAnMcpEndpoint(string path)
    {
        // Without the MCP server, the request falls through to the dashboard's pages, which neither challenge nor answer it.
        using var response = await PostMcpInitializeAsync(path);
        response.StatusCode.ShouldNotBe(HttpStatusCode.Unauthorized);
        response.IsSuccessStatusCode.ShouldBeFalse();
    }

    [Then(@"^""([^""]+)"" answers 404$")]
    public async Task ThenAnswers404(string path)
    {
        var http = await RunningAsync();
        using var response = await http.GetAsync(path);
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [AfterTestRun]
    public static void DeleteInstallation()
    {
        if (Installed.IsValueCreated && Installed.Value.IsCompletedSuccessfully)
        {
            foreach (var dir in Installed.Value.Result.Folders)
            {
                TryDelete(dir);
            }
        }
    }

    public void Dispose()
    {
        _http?.Dispose();
        if (_app is { HasExited: false })
        {
            _app.Kill(entireProcessTree: true);
            _app.WaitForExit(10_000);
        }

        _app?.Dispose();
        _temporary.ForEach(TryDelete);
    }

    private static async Task<Installation> InstallAsync()
    {
        var feed = Dotnet.NewTempDirectory("cronlyn-feed");
        var hive = Dotnet.NewTempDirectory("cronlyn-hive");
        foreach (var project in SourcePackages)
        {
            await Dotnet.PackAsync(project, feed);
        }

        var nupkg = Directory.GetFiles(feed, "Cronlyn.Templates.*.nupkg").Single();
        await Dotnet.RunAsync(feed, "new", "install", nupkg, "--debug:custom-hive", hive);
        var version = Path.GetFileNameWithoutExtension(nupkg)["Cronlyn.Templates.".Length..];
        return new Installation(feed, hive, Dotnet.NewTempDirectory("cronlyn-packages"), version);
    }

    /// <summary>Starts the project with <c>dotnet run</c> (restore, build, start) once, and waits until it answers HTTP requests.</summary>
    private async Task<HttpClient> RunningAsync()
    {
        if (_http is not null)
        {
            return _http;
        }

        var url = $"http://127.0.0.1:{Dotnet.FreePort()}";
        _app = Dotnet.Start(_project, ["run"], _output, new Dictionary<string, string> { ["ASPNETCORE_URLS"] = url });
        var http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(30) };
        var deadline = DateTime.UtcNow.AddMinutes(4);
        while (DateTime.UtcNow < deadline && !_app.HasExited)
        {
            try
            {
                using var _ = await http.GetAsync("/");
                return _http = http;
            }
            catch (HttpRequestException)
            {
                await Task.Delay(500); // Not listening yet.
            }
        }

        http.Dispose();
        throw new TimeoutException($"The app never answered on {url} (exited: {_app.HasExited}).\n{Dotnet.Text(_output)}");
    }

    private async Task<HttpResponseMessage> PostMcpInitializeAsync(string path)
    {
        var http = await RunningAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"specs","version":"1.0"}}}""",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return await http.SendAsync(request);
    }

    private string ProjectFile() => File.ReadAllText(Path.Combine(_project, $"{ProjectName}.csproj"));

    private string Program() => File.ReadAllText(Path.Combine(_project, "Program.cs"));

    private Dictionary<string, string> Code() =>
        Directory.GetFiles(_project, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToDictionary(p => Path.GetFileName(p), File.ReadAllText);

    private JsonDocument AppSettings() => JsonDocument.Parse(File.ReadAllText(Path.Combine(_project, "appsettings.json")), JsonWithComments);

    private string Temporary(string prefix)
    {
        var dir = Dotnet.NewTempDirectory(prefix);
        _temporary.Add(dir);
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort: the OS cleans the temp folder.
        }
    }

    [GeneratedRegex(@"Include=""(Cronlyn[^""]*)"" Version=""([^""]*)""")]
    private static partial Regex CronlynPackageReference();

    [Then(@"^the project targets ""([^""]+)"" with the EF Core (\d+) packages$")]
    public void ThenTheProjectTargetsWithTheEfCorePackages(string framework, int efCore)
    {
        var csproj = ProjectFile();
        csproj.ShouldContain($"<TargetFramework>{framework}</TargetFramework>");
        EfCorePackageReference().Match(csproj).Groups[1].Value.ShouldBe(efCore.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [GeneratedRegex(@"Include=""Microsoft\.EntityFrameworkCore\.Sqlite"" Version=""(\d+)\.")]
    private static partial Regex EfCorePackageReference();

    [Then(@"^the project's ""CLAUDE.md"" points coding assistants to the ""llms.txt"" inside the ""Cronlyn"" package at that version$")]
    public void ThenClaudeMdPointsToThePackagedDocs()
    {
        var claudeMd = File.ReadAllText(Path.Combine(_project, "CLAUDE.md"));
        claudeMd.ShouldContain($".nuget/packages/cronlyn/{_installation.TemplatesVersion}/docs/llms.txt");
    }
}
