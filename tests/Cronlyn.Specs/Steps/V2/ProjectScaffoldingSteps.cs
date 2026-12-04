using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Cronlyn.Specs.Steps.Docs;

namespace Cronlyn.Specs.Steps.V2;

/// <summary>
/// ProjectScaffolding (owned by DOCS). Packs the src projects into a local feed, installs Cronlyn.Templates into an isolated
/// template hive, creates a project with <c>dotnet new cronlyn-worker</c> and runs it. The generated project restores the Cronlyn
/// packages from the local feed into its own packages folder (the user's global folder is only a fallback for the other packages),
/// so a stale Cronlyn in the NuGet cache never hides the current source.
/// </summary>
[Binding]
public sealed class ProjectScaffoldingSteps : IDisposable
{
    private static readonly string[] SourcePackages = ["Cronlyn", "Cronlyn.EntityFrameworkCore", "Cronlyn.Dashboard", "Cronlyn.Mcp"];

    private readonly List<string> _temporary = [];
    private string _feed = "";
    private string _hive = "";
    private string _project = "";
    private Process? _app;

    [Given(@"^the ""([^""]+)"" package is installed$")]
    public async Task GivenThePackageIsInstalled(string package)
    {
        _feed = Temporary("cronlyn-feed");
        _hive = Temporary("cronlyn-hive");
        foreach (var project in SourcePackages.Append(package))
        {
            await Dotnet.PackAsync(project, _feed);
        }

        var nupkg = Directory.GetFiles(_feed, $"{package}.*.nupkg").Single();
        await Dotnet.RunAsync(_feed, "new", "install", nupkg, "--debug:custom-hive", _hive);
    }

    [When(@"^I run ""dotnet ([^""]+)""$")]
    public async Task WhenIRun(string command)
    {
        _project = Path.Combine(Temporary("cronlyn-new"), "SampleWorker");
        Directory.CreateDirectory(_project);
        await Dotnet.RunAsync(_project, [.. command.Split(' ', StringSplitOptions.RemoveEmptyEntries), "--debug:custom-hive", _hive]);
    }

    [Then(@"^the project contains a sample job, SQLite storage, the dashboard and the MCP server$")]
    public void ThenTheProjectContainsTheSampleSetup()
    {
        var csproj = File.ReadAllText(Path.Combine(_project, "SampleWorker.csproj"));
        foreach (var reference in SourcePackages.Append("Microsoft.EntityFrameworkCore.Sqlite"))
        {
            Assert.Contains($"Include=\"{reference}\"", csproj, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("CRONLYN_VERSION", csproj, StringComparison.Ordinal);

        var code = Directory.GetFiles(_project, "*.cs", SearchOption.AllDirectories).ToDictionary(p => Path.GetFileName(p), File.ReadAllText);
        Assert.Contains(code.Values, c => c.Contains("[CronlynJob(", StringComparison.Ordinal));

        var program = code["Program.cs"];
        foreach (var call in new[] { "UseSqlite(", "UseEntityFrameworkCore<", "AddCronlynDashboard(", "MapCronlynDashboard(", "AddMcp(", "MapCronlynMcp(" })
        {
            Assert.Contains(call, program, StringComparison.Ordinal);
        }
    }

    [Then(@"^after ""dotnet run"" the dashboard answers local requests at ""([^""]+)""$")]
    public async Task ThenAfterDotnetRunTheDashboardAnswers(string path)
    {
        var packages = Temporary("cronlyn-packages");
        var userPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        await File.WriteAllTextAsync(Path.Combine(_project, "nuget.config"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <config>
                <add key="globalPackagesFolder" value="{packages}" />
              </config>
              <fallbackPackageFolders>
                <clear />
                <add key="user" value="{userPackages}" />
              </fallbackPackageFolders>
              <packageSources>
                <clear />
                <add key="local" value="{_feed}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="local">
                  <package pattern="Cronlyn" />
                  <package pattern="Cronlyn.*" />
                </packageSource>
                <packageSource key="nuget.org">
                  <package pattern="*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """);

        var url = $"http://127.0.0.1:{FreePort()}";
        var output = new StringBuilder();
        _app = Dotnet.Start(_project, ["run"], output, new Dictionary<string, string> { ["ASPNETCORE_URLS"] = url });

        using var http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(10) };
        var deadline = DateTime.UtcNow.AddMinutes(4); // restore + build + start
        HttpStatusCode? last = null;
        while (DateTime.UtcNow < deadline && !_app.HasExited)
        {
            try
            {
                using var response = await http.GetAsync(path);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }

                last = response.StatusCode;
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }

            await Task.Delay(500);
        }

        Assert.Fail($"GET {path} never succeeded (last status: {last?.ToString() ?? "no answer"}, app exited: {_app.HasExited}).\n{Dotnet.Text(output)}");
    }

    public void Dispose()
    {
        if (_app is { HasExited: false })
        {
            _app.Kill(entireProcessTree: true);
            _app.WaitForExit(10_000);
        }

        _app?.Dispose();
        foreach (var dir in _temporary)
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
    }

    private string Temporary(string prefix)
    {
        var dir = Dotnet.NewTempDirectory(prefix);
        _temporary.Add(dir);
        return dir;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
