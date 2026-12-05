using System.Diagnostics;
using System.Text.Json;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static Cronlyn.E2E.TestHelpers;

namespace Cronlyn.E2E;

/// <summary>
/// A Node.js job whose script imports a real npm package: the jobs folder is copied to a temporary folder, <c>npm ci</c> installs its
/// <c>package-lock.json</c> (network needed), then the job runs and writes a run report. Skips when node or npm is not on PATH. The specs cover
/// the rest with dependency-free scripts.
/// </summary>
[Trait("Category", "slow")]
public sealed class NodeTests
{
    [Fact]
    public async Task A_script_that_imports_a_package_installed_by_npm_ci_runs_as_a_job()
    {
        if (!OnPath("node") || !OnPath(OperatingSystem.IsWindows() ? "npm.cmd" : "npm"))
        {
            throw SkipException.ForSkip("node or npm is not on PATH: install Node.js (https://nodejs.org/) to run the Node.js job with an npm package.");
        }

        var jobs = Path.Combine(Path.GetTempPath(), $"cronlyn-e2e-node-{Guid.NewGuid():N}");
        Directory.CreateDirectory(jobs);
        try
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", "node")))
            {
                File.Copy(file, Path.Combine(jobs, Path.GetFileName(file)));
            }

            await NpmCiAsync(jobs);

            var builder = Host.CreateApplicationBuilder();
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Services.AddCronlyn(cronlyn =>
            {
                cronlyn.AddNodeJs();
                cronlyn.AddNodeJsJob("count-days", Path.Combine(jobs, "count-days.mjs"), job =>
                {
                    job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1));
                    job.Timeout = TimeSpan.FromMinutes(1);
                });
            });

            using var host = builder.Build();
            await host.StartAsync(Cancellation);
            var storage = host.Services.GetRequiredService<IJobStorage>();
            using var scope = host.Services.CreateScope();
            var id = await scope.ServiceProvider.GetRequiredService<IJobScheduler>()
                .EnqueueAsync("count-days", JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["duration"] = "3 weeks" }), cancellationToken: Cancellation);

            JobExecution? job = null;
            await EventuallyAsync(
                async () => (job = await storage.GetJobAsync(id, Cancellation)) is { State: JobState.Succeeded or JobState.DeadLettered },
                $"job {id} to finish",
                TimeSpan.FromMinutes(2));

            var attempt = (await storage.GetAttemptsAsync(id, Cancellation)).ShouldHaveSingleItem();
            job!.State.ShouldBe(JobState.Succeeded, attempt.ExceptionMessage);
            attempt.Summary.ShouldBe("3 weeks is 21 days");
            attempt.Metrics["days"].ShouldBe(21);
            (await storage.GetLogsAsync(id, cancellationToken: Cancellation)).ShouldContain(e => e.Message == "3 weeks is 21 days");
            await host.StopAsync(Cancellation);
        }
        finally
        {
            Directory.Delete(jobs, recursive: true);
        }
    }

    private static bool OnPath(string executable)
        => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() && !executable.Contains('.', StringComparison.Ordinal) ? executable + ".exe" : executable)));

    /// <summary>What a deployment does in the jobs folder: installs the locked dependencies, nothing else.</summary>
    private static async Task NpmCiAsync(string folder)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "npm.cmd" : "npm")
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "ci", "--ignore-scripts", "--no-audit", "--no-fund" })
        {
            start.ArgumentList.Add(argument);
        }

        using var npm = Process.Start(start)!;
        var output = npm.StandardOutput.ReadToEndAsync(Cancellation);
        var errors = npm.StandardError.ReadToEndAsync(Cancellation);
        await npm.WaitForExitAsync(Cancellation);
        npm.ExitCode.ShouldBe(0, $"npm ci failed: {await output}{await errors}");
    }
}
