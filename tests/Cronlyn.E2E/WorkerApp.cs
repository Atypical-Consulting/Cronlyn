using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cronlyn.Specs.Steps.Docs;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;

namespace Cronlyn.E2E;

/// <summary>
/// The app under test, made the way a user makes it: the src projects are packed into a local feed, Cronlyn.Templates is installed in an
/// isolated template hive, <c>dotnet new cronlyn-worker</c> creates the project and <c>dotnet run</c> starts it. Then, as a user would, the
/// project gets test users (a sign-in endpoint for the template's bearer-token scheme, driven by configuration), <c>cronlyn.Security</c>
/// mapping their roles to permissions plus an API key from configuration, and two test jobs. Three instances run from the same build:
/// <list type="bullet">
/// <item><see cref="Url"/>: test users, security and the API key <see cref="ApiKeyName"/>, on the loopback interface.</item>
/// <item><see cref="DefaultsUrl"/>: no configuration at all, so the template defaults apply (dashboard for local requests only), on every interface.</item>
/// <item><see cref="HostThemeUrl"/>: the template defaults, with the dashboard in a host's palette and theme (App/HostTheme.cs), on the loopback interface.</item>
/// </list>
/// </summary>
public sealed class WorkerApp : IAsyncLifetime
{
    private static readonly string[] Packages = ["Cronlyn", "Cronlyn.EntityFrameworkCore", "Cronlyn.Dashboard", "Cronlyn.Api", "Cronlyn.Mcp", "Cronlyn.Templates"];

    /// <summary>name → roles. Passwords are random per run.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Users = new Dictionary<string, string[]>
    {
        ["ada"] = ["admin", "operator", "CronlynApprover"], // every permission, approver
        ["vic"] = ["viewer"],                              // jobs:read, audit:read
        ["rita"] = ["reader"],                             // jobs:read
        ["otto"] = ["operator", "admin"],                  // MCP: jobs:write and jobs:delete
        ["nora"] = [],                                     // signed in, no permission
    };

    /// <summary>The name of the API key the configured instance accepts, with <c>jobs:read, jobs:write</c>.</summary>
    public const string ApiKeyName = "ci-pipeline";

    /// <summary>The API key itself, random per run; only its SHA-256 reaches the app.</summary>
    public string ApiKey { get; } = "crn_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private readonly Dictionary<string, string> _passwords = Users.Keys.ToDictionary(u => u, _ => Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string> _tokens = [];
    private readonly List<string> _temporary = [];
    private readonly List<(Process Process, StringBuilder Output)> _apps = [];

    public string Url { get; private set; } = "";

    /// <summary>The app whose dashboard takes its host's palette and theme (App/HostTheme.cs).</summary>
    public string HostThemeUrl { get; private set; } = "";

    public int DefaultsPort { get; private set; }

    public string DefaultsUrl => $"http://127.0.0.1:{DefaultsPort}";

    public string ProjectDirectory { get; private set; } = "";

    public string McpEndpoint => Url + "/cronlyn/mcp";

    public async ValueTask InitializeAsync()
    {
        var feed = Temporary("cronlyn-e2e-feed");
        var hive = Temporary("cronlyn-e2e-hive");
        foreach (var package in Packages)
        {
            await Dotnet.PackAsync(package, feed);
        }

        await Dotnet.RunAsync(feed, "new", "install", Directory.GetFiles(feed, "Cronlyn.Templates.*.nupkg").Single(), "--debug:custom-hive", hive);

        ProjectDirectory = Path.Combine(Temporary("cronlyn-e2e-app"), "E2EWorker");
        Directory.CreateDirectory(ProjectDirectory);
        // --no-restore: the nuget.config that points at the local feed is written next.
        await Dotnet.RunAsync(ProjectDirectory, "new", "cronlyn-worker", "--no-restore", "--debug:custom-hive", hive);
        await Dotnet.WriteLocalFeedNuGetConfigAsync(ProjectDirectory, feed, Temporary("cronlyn-e2e-packages"));
        AddTestSetup();
        await Dotnet.RunAsync(ProjectDirectory, "build", "--disable-build-servers", "-nodeReuse:false");

        Url = $"http://127.0.0.1:{Dotnet.FreePort()}";
        var configured = new Dictionary<string, string>
        {
            // The hash the docs tell users to compute: SHA-256 of the key, lowercase hex.
            [$"Cronlyn__ApiKeys__{ApiKeyName}__Hash"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ApiKey))),
            [$"Cronlyn__ApiKeys__{ApiKeyName}__Permissions"] = "jobs:read, jobs:write",
        };
        foreach (var (user, roles) in Users)
        {
            configured[$"TestUsers__{user}__Password"] = _passwords[user];
            for (var i = 0; i < roles.Length; i++)
            {
                configured[$"TestUsers__{user}__Roles__{i}"] = roles[i];
            }
        }

        DefaultsPort = Dotnet.FreePort();
        var defaults = new Dictionary<string, string> { ["ConnectionStrings__cronlyn"] = "Data Source=defaults.db" };
        HostThemeUrl = $"http://127.0.0.1:{Dotnet.FreePort()}";
        var hostTheme = new Dictionary<string, string> { ["ConnectionStrings__cronlyn"] = "Data Source=host-theme.db", ["HostTheme"] = "true" };

        await Task.WhenAll(
            StartAsync(Url, configured, HttpStatusCode.Unauthorized),
            StartAsync($"http://0.0.0.0:{DefaultsPort}", defaults, HttpStatusCode.OK, DefaultsUrl),
            StartAsync(HostThemeUrl, hostTheme, HttpStatusCode.OK));
    }

    /// <summary>What a user adds to the generated project: two files, and a few lines in Program.cs.</summary>
    private void AddTestSetup()
    {
        var setup = Path.Combine(ProjectDirectory, "E2E");
        Directory.CreateDirectory(setup);
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "App")))
        {
            File.Copy(file, Path.Combine(setup, Path.GetFileName(file)));
        }

        var program = Path.Combine(ProjectDirectory, "Program.cs");
        var code = File.ReadAllText(program);
        foreach (var (anchor, replacement) in new[]
        {
            ("""cronlyn.AddHeartbeatJob(job => job.RunOn("* * * * *"));""",
             """
             cronlyn.AddHeartbeatJob(job => job.RunOn("* * * * *"));
                 cronlyn.AddSlowProgressJob(job => job.RunOn("0 0 1 1 *"));
                 cronlyn.AddAlwaysFailsJob(job => { job.RunOn("0 0 1 1 *"); job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1)); });
                 E2ESetup.TestUsers.AddSecurity(cronlyn, builder.Configuration);
             """),
            ("""s.ExposeJobs("heartbeat")""",
             """s.ExposeJobs("heartbeat", "always-fails", "slow-progress").RequireApproval(CronlynAction.Delete)"""),
            ("app.MapCronlynDashboard();",
             """
             E2ESetup.HostTheme.MapDashboard(app);
             E2ESetup.TestUsers.MapTestLogin(app);
             """),
        })
        {
            code.ShouldContain(anchor);
            code = code.Replace(anchor, replacement, StringComparison.Ordinal);
        }

        File.WriteAllText(program, code);
    }

    private async Task StartAsync(string url, Dictionary<string, string> environment, HttpStatusCode ready, string? probeUrl = null)
    {
        var output = new StringBuilder();
        var process = Dotnet.Start(ProjectDirectory, ["run", "--no-build", "--", "--urls", url], output, environment);
        _apps.Add((process, output));

        using var http = new HttpClient { BaseAddress = new Uri(probeUrl ?? url), Timeout = TimeSpan.FromSeconds(10) };
        var deadline = DateTime.UtcNow.AddMinutes(2);
        HttpStatusCode? last = null;
        while (DateTime.UtcNow < deadline && !process.HasExited)
        {
            try
            {
                using var response = await http.GetAsync("/cronlyn");
                if (response.StatusCode == ready)
                {
                    return;
                }

                last = response.StatusCode;
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }
            catch (TaskCanceledException e) when (e.InnerException is TimeoutException)
            {
                // Listening, but its first response takes longer than the client's timeout on a loaded machine.
            }

            await Task.Delay(250);
        }

        throw new InvalidOperationException($"The app at {url} never answered {ready} (last: {last?.ToString() ?? "no answer"}).\n{Dotnet.Text(output)}");
    }

    /// <summary>A bearer token from the test sign-in endpoint.</summary>
    public async Task<string> TokenAsync(string user)
    {
        lock (_tokens)
        {
            if (_tokens.TryGetValue(user, out var cached))
            {
                return cached;
            }
        }

        using var http = new HttpClient();
        using var response = await http.PostAsJsonAsync(Url + "/test-login", new { user, password = _passwords[user] });
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
        lock (_tokens)
        {
            _tokens[user] = token;
        }

        return token;
    }

    /// <summary>The official MCP client over Streamable HTTP, signed in as <paramref name="user"/>.</summary>
    public async Task<McpClient> McpAsync(string user)
        => await McpWithHeaderAsync("Authorization", "Bearer " + await TokenAsync(user));

    /// <summary>The official MCP client over Streamable HTTP, with the API key <see cref="ApiKey"/> in the <c>X-Api-Key</c> header.</summary>
    public Task<McpClient> McpWithApiKeyAsync() => McpWithHeaderAsync("X-Api-Key", ApiKey);

    private async Task<McpClient> McpWithHeaderAsync(string header, string value)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(McpEndpoint),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [header] = value },
        });
        // A cold app can answer its first request after the SDK's 5 s discover probe, which then fails the connection instead of falling back.
        return await McpClient.CreateAsync(transport, new McpClientOptions { DiscoverProbeTimeout = Timeout.InfiniteTimeSpan }, cancellationToken: TestContext.Current.CancellationToken);
    }

    /// <summary>The audit log, read from the app's SQLite database (the dashboard has no audit page).</summary>
    public async Task<List<(string Actor, string Source, string Action, string? Target)>> AuditAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(ProjectDirectory, "cronlyn.db")};Mode=ReadOnly");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Actor, Source, Action, Target FROM cronlyn_audit ORDER BY Timestamp";
        await using var reader = await command.ExecuteReaderAsync();
        var entries = new List<(string, string, string, string?)>();
        while (await reader.ReadAsync())
        {
            entries.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return entries;
    }

    /// <summary>The app's console output, for failure messages.</summary>
    public string Output => string.Join("\n----\n", _apps.Select(a => Dotnet.Text(a.Output)));

    public async ValueTask DisposeAsync()
    {
        foreach (var (process, _) in _apps)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            process.Dispose();
        }

        SqliteConnection.ClearAllPools();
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
}

[CollectionDefinition(Name)]
public sealed class WorkerAppCollection : ICollectionFixture<WorkerApp>
{
    public const string Name = "worker app";
}
