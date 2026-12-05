using System.Diagnostics;
using System.Text;

namespace Cronlyn.Specs.Steps.Docs;

/// <summary>Finds the repository and runs the dotnet CLI from steps (pack, new, run). Used by the DOCS and ProjectScaffolding steps.</summary>
public static class Dotnet
{
    /// <summary>Serializes <c>dotnet pack</c> runs: two scenarios packing the same project at once would race on its obj folder.</summary>
    public static readonly SemaphoreSlim PackLock = new(1, 1);

    /// <summary>
    /// The version of every package this test run packs: unique, so that a released Cronlyn of the same version in the user's NuGet folder
    /// (a fallback folder of the generated projects) never stands in for the current source.
    /// </summary>
    public static readonly string LocalPackageVersion = $"0.0.0-local-{Guid.NewGuid():N}";

    /// <summary>The folder that holds <c>Cronlyn.slnx</c>.</summary>
    public static string RepositoryRoot { get; } = FindRepositoryRoot();

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Cronlyn.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException($"Cronlyn.slnx not found above {AppContext.BaseDirectory}.");
    }

    public static string NewTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Starts <c>dotnet</c> with the build servers off, so no orphan MSBuild or compiler node holds the output pipes open.</summary>
    public static Process Start(string workingDirectory, IEnumerable<string> arguments, StringBuilder output, IDictionary<string, string>? environment = null)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        // The test host's own MSBuild variables would point the child at the wrong SDK pieces.
        foreach (var name in new[] { "MSBuildExtensionsPath", "MSBuildSDKsPath", "MSBUILD_EXE_PATH", "MSBuildLoadMicrosoftTargetsReadOnly" })
        {
            info.Environment.Remove(name);
        }

        info.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        info.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        info.Environment["UseSharedCompilation"] = "false";
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            info.Environment[key] = value;
        }

        var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => Append(output, e.Data);
        process.ErrorDataReceived += (_, e) => Append(output, e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    /// <summary>Runs <c>dotnet</c> to completion and fails the step with the command's output if it exits with an error.</summary>
    public static async Task<string> RunAsync(string workingDirectory, params string[] arguments)
    {
        var output = new StringBuilder();
        using var process = Start(workingDirectory, arguments, output);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException cancelled)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"dotnet {string.Join(' ', arguments)} did not finish within 5 minutes.\n{Text(output)}", cancelled);
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"dotnet {string.Join(' ', arguments)} exited with {process.ExitCode}.\n{Text(output)}");
        }

        return Text(output);
    }

    /// <summary>Packs a project of <c>src/</c> into <paramref name="outputDirectory"/>, at <see cref="LocalPackageVersion"/>.</summary>
    public static async Task PackAsync(string project, string outputDirectory)
    {
        await PackLock.WaitAsync();
        try
        {
            // The Specs and the E2E tests run in parallel processes and pack the same projects: a lock file serializes them too.
            using var crossProcess = await LockFileAsync(Path.Combine(Path.GetTempPath(), "cronlyn-pack.lock"));
            await RunAsync(RepositoryRoot, "pack", Path.Combine("src", project), "--output", outputDirectory, $"-p:PackageVersion={LocalPackageVersion}", "--disable-build-servers", "-nodeReuse:false");
        }
        finally
        {
            PackLock.Release();
        }
    }

    private static async Task<FileStream> LockFileAsync(string path)
    {
        var deadline = DateTime.UtcNow.AddMinutes(10);
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250);
            }
        }
    }

    /// <summary>
    /// Writes a <c>nuget.config</c> into <paramref name="projectDirectory"/> that restores the Cronlyn packages from <paramref name="feed"/>
    /// into <paramref name="packagesDirectory"/>, so a stale Cronlyn in the user's NuGet cache never hides the current source. The user's
    /// global packages folder is only a fallback for the other packages.
    /// </summary>
    public static Task WriteLocalFeedNuGetConfigAsync(string projectDirectory, string feed, string packagesDirectory)
    {
        var userPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        return File.WriteAllTextAsync(Path.Combine(projectDirectory, "nuget.config"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <config>
                <add key="globalPackagesFolder" value="{packagesDirectory}" />
              </config>
              <fallbackPackageFolders>
                <clear />
                <add key="user" value="{userPackages}" />
              </fallbackPackageFolders>
              <packageSources>
                <clear />
                <add key="local" value="{feed}" />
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
    }

    /// <summary>A TCP port nothing listens on right now.</summary>
    public static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    public static string Text(StringBuilder output)
    {
        lock (output)
        {
            return output.ToString();
        }
    }

    private static void Append(StringBuilder output, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (output)
        {
            output.AppendLine(line);
        }
    }
}
