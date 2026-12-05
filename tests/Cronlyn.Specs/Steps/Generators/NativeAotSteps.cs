using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Cronlyn.Specs.Steps.Generators;

/// <summary>
/// GEN work package: "Run in a NativeAOT published application". Publishes tests/Cronlyn.AotSample with PublishAot=true (cached
/// until a source of Cronlyn, the generator or the sample changes), then runs the native executable, which enqueues one job.
/// </summary>
[Binding]
public sealed partial class NativeAotSteps(CronlynTestContext context)
{
    private static readonly SemaphoreSlim PublishLock = new(1, 1);
    private PublishedApp? _app;
    private JobState? _state;

    [Given(@"^an application published with PublishAot=true$")]
    public async Task GivenAnApplicationPublishedWithPublishAot()
    {
        _app = await PublishAsync();
        context.EnqueueOverride = async () =>
        {
            var (id, state) = await RunAsync(_app.Executable);
            _state = state;
            return id;
        };
        context.JobStateOverride = () => Task.FromResult(_state ?? throw new InvalidOperationException("The application has not run."));
    }

    [Then(@"^the publish step emits no trimming or AOT warnings from the Cronlyn package$")]
    public void ThenThePublishStepEmitsNoTrimmingOrAotWarnings()
    {
        // MSBuild ends every line with the project path ("[.../Cronlyn.AotSample.csproj]"): look at the warning itself.
        var fromCronlyn = _app!.Warnings.Where(w => ProjectSuffix().Replace(w, "").Contains("Cronlyn", StringComparison.Ordinal)).ToList();
        fromCronlyn.ShouldBeEmpty(string.Join("\n", fromCronlyn));
    }

    private sealed record PublishedApp(string Executable, IReadOnlyList<string> Warnings);

    private static async Task<PublishedApp> PublishAsync()
    {
        var root = RepositoryRoot();
        var sample = Path.Combine(root, "tests", "Cronlyn.AotSample");
        // The sample targets the framework these specs run on (net11.0, or net10.0 with -p:CronlynTargetFramework=net10.0): each
        // run checks the Cronlyn package's NativeAOT and trimming on that framework.
        var framework = $"net{Environment.Version.Major}.0";
        var output = Path.Combine(sample, "bin", "aot", framework);
        var stamp = Path.Combine(output, ".publish-stamp");
        var executable = Path.Combine(output, OperatingSystem.IsWindows() ? "Cronlyn.AotSample.exe" : "Cronlyn.AotSample");

        // The publish takes minutes; reuse it (and the warnings it printed) while no input changed.
        var inputs = new[] { Path.Combine(root, "src", "Cronlyn"), Path.Combine(root, "src", "Cronlyn.Generators"), Path.Combine(root, "src", "Cronlyn.Scripts"), sample }
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Concat(Directory.EnumerateFiles(root, "Directory.*.props"))
            .Max(f => File.GetLastWriteTimeUtc(f).Ticks)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);

        await PublishLock.WaitAsync();
        try
        {
            if (File.Exists(stamp) && File.Exists(executable) && File.ReadLines(stamp).FirstOrDefault() == inputs)
            {
                return new PublishedApp(executable, [.. File.ReadLines(stamp).Skip(1)]);
            }

            // An up-to-date ILC step prints no warnings, which would hide them: start from clean intermediates.
            foreach (var dir in new[] { output, Path.Combine(sample, "obj", "Release", framework) }.Where(Directory.Exists))
            {
                Directory.Delete(dir, recursive: true);
            }

            var (exitCode, log) = await RunProcessAsync("dotnet",
                ["publish", Path.Combine(sample, "Cronlyn.AotSample.csproj"), "-c", "Release", "-o", output, $"-p:CronlynTargetFramework={framework}", "-nologo", "-tl:off"],
                TimeSpan.FromMinutes(10));
            exitCode.ShouldBe(0, $"dotnet publish failed:\n{log}");

            var warnings = log.Split('\n').Select(l => l.Trim()).Where(l => AotWarning().IsMatch(l)).Distinct().ToList();
            await File.WriteAllLinesAsync(stamp, [inputs, .. warnings]);
            return new PublishedApp(executable, warnings);
        }
        finally
        {
            PublishLock.Release();
        }
    }

    private static async Task<(JobId Id, JobState State)> RunAsync(string executable)
    {
        var (exitCode, log) = await RunProcessAsync(executable, [], TimeSpan.FromMinutes(1));
        exitCode.ShouldBe(0, $"The NativeAOT application failed:\n{log}");
        // The host logs around it: find the "<job id> <state>" line the sample prints.
        var result = ResultLine().Match(log);
        result.Success.ShouldBeTrue($"The NativeAOT application printed no job result:\n{log}");
        return (JobId.Parse(result.Groups["id"].Value, CultureInfo.InvariantCulture), Enum.Parse<JobState>(result.Groups["state"].Value));
    }

    private static async Task<(int ExitCode, string Output)> RunProcessAsync(string fileName, IEnumerable<string> arguments, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(fileName) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
        }
        catch (OperationCanceledException cancelled)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{fileName} did not finish within {timeout}:\n{await stdout}\n{await stderr}", cancelled);
        }

        return (process.ExitCode, await stdout + await stderr);
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Cronlyn.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Cronlyn.slnx not found above the test output directory.");
    }

    /// <summary>Trimming (IL2xxx) and AOT (IL3xxx) warnings.</summary>
    [GeneratedRegex(@"warning IL[23]\d{3}")]
    private static partial Regex AotWarning();

    [GeneratedRegex(@"^(?<id>[0-9a-f]{32}) (?<state>\w+)\r?$", RegexOptions.Multiline | RegexOptions.ExplicitCapture)]
    private static partial Regex ResultLine();

    [GeneratedRegex(@"\s*\[[^\]]+\.csproj[^\]]*\]$")]
    private static partial Regex ProjectSuffix();
}
