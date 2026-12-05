using System.Text.Json;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static Cronlyn.E2E.TestHelpers;

namespace Cronlyn.E2E;

/// <summary>
/// A Python job on the default runner, <c>uv run --script</c>: a PEP 723 script that imports pandas, which uv downloads on first use (network
/// needed), sums a CSV and writes a run report. Skips when uv is not on PATH. The specs cover the rest with python3 and stdlib scripts.
/// </summary>
[Trait("Category", "slow")]
public sealed class PythonTests
{
    [Fact]
    public async Task A_PEP_723_script_that_imports_pandas_runs_through_uv()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        if (!path.Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? "uv.exe" : "uv"))))
        {
            throw SkipException.ForSkip("uv is not on PATH: install it (https://docs.astral.sh/uv/) to run the Python job through uv.");
        }

        var csv = Path.Combine(Path.GetTempPath(), $"cronlyn-e2e-{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(csv, "item,amount\nbonds,1200\nshares,800\ncash,42\n", Cancellation);
        try
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Services.AddCronlyn(cronlyn =>
            {
                cronlyn.AddPython();
                cronlyn.AddPythonJob("pandas-report", Path.Combine(AppContext.BaseDirectory, "Fixtures", "python", "pandas_report.py"), job =>
                {
                    job.Retry = RetryPolicy.Exponential(1, TimeSpan.FromSeconds(1));
                    job.Timeout = TimeSpan.FromMinutes(5); // the first run downloads pandas
                });
            });

            using var host = builder.Build();
            await host.StartAsync(Cancellation);
            var storage = host.Services.GetRequiredService<IJobStorage>();
            using var scope = host.Services.CreateScope();
            var id = await scope.ServiceProvider.GetRequiredService<IJobScheduler>()
                .EnqueueAsync("pandas-report", JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["path"] = csv }), cancellationToken: Cancellation);

            JobExecution? job = null;
            await EventuallyAsync(
                async () => (job = await storage.GetJobAsync(id, Cancellation)) is { State: JobState.Succeeded or JobState.DeadLettered },
                $"job {id} to finish",
                TimeSpan.FromMinutes(6));

            var attempt = (await storage.GetAttemptsAsync(id, Cancellation)).ShouldHaveSingleItem();
            job!.State.ShouldBe(JobState.Succeeded, attempt.ExceptionMessage);
            attempt.Summary.ShouldBe("Summed 3 rows: 2042");
            attempt.Metrics["total"].ShouldBe(2042);
            (await storage.GetLogsAsync(id, cancellationToken: Cancellation)).ShouldContain(e => e.Message == "3 rows, total 2042");
            await host.StopAsync(Cancellation);
        }
        finally
        {
            File.Delete(csv);
        }
    }
}
