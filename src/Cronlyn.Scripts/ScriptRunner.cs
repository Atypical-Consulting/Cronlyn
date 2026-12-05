using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Cronlyn.Remote;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Scripts;

/// <summary>What a script job starts: the executable, its arguments (the script's full path among them), and how it is stopped.</summary>
/// <param name="FileName">The executable, a path or a name looked up on <c>PATH</c>.</param>
/// <param name="Arguments">Passed through <see cref="ProcessStartInfo.ArgumentList"/>, never a shell.</param>
/// <param name="StopGracePeriod">How long the process has after <c>SIGTERM</c> before its tree is killed.</param>
/// <param name="MissingCommandFix">The fix of the <c>CRN-SCRIPT-NOT-FOUND</c> error when the executable cannot be started.</param>
/// <param name="Environment">Variables added to the host's environment, before the <c>CRONLYN_*</c> ones.</param>
internal sealed record ScriptCommand(
    string FileName,
    IReadOnlyList<string> Arguments,
    TimeSpan StopGracePeriod,
    string MissingCommandFix,
    IReadOnlyDictionary<string, string> Environment);

/// <summary>A script registered for a job, checked at startup.</summary>
internal sealed record ScriptFile(string JobName, string Path);

/// <summary>The job type of every script job: it has no class of its own.</summary>
internal sealed class ScriptJob;

/// <summary>
/// Runs one execution of a script job as one process, whatever the runtime (Python, Node.js): payload on standard input, output to the
/// execution logs, exit code as the outcome, an optional run report, and SIGTERM then a kill of the process tree when the token is cancelled.
/// </summary>
internal static partial class ScriptRunner
{
    internal const string ExitCodeTag = "cronlyn.script.exit_code";
    internal const int MaxLineLength = 4000;
    internal const int StandardErrorTail = 20;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Registers a script job: its job definition (payload: any JSON) and its script for the startup check. <paramref name="command"/> builds
    /// the command of each execution from the execution's services and the script's full path.
    /// </summary>
    // CS1573: the other parameters are those of the public Add*Job methods, documented there.
#pragma warning disable CS1573
    internal static CronlynBuilder AddJob(
        CronlynBuilder cronlyn, string name, string scriptPath, Action<JobBuilder>? configure, Func<IServiceProvider, string, ScriptCommand> command)
    {
        ArgumentNullException.ThrowIfNull(cronlyn);
        ArgumentException.ThrowIfNullOrWhiteSpace(scriptPath);
        var options = new JobBuilder();
        configure?.Invoke(options);
        cronlyn.Add(new JobDefinition(name, typeof(ScriptJob), typeof(JsonElement), null, RemoteJson.Default.JsonElement, null, options,
            invoker: async (services, context, payload, cancellationToken) =>
            {
                var root = ContentRoot(services);
                await RunAsync(services, context, command(services, Path.GetFullPath(scriptPath, root)), root, payload, cancellationToken);
                return null;
            },
            serializePayload: payload => CronlynBuilder.SerializePayload(name, payload, RemoteJson.Default.JsonElement)));
        cronlyn.Services.AddSingleton(new ScriptFile(name, scriptPath));
        cronlyn.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ScriptFileCheck>());
        return cronlyn;
    }
#pragma warning restore CS1573

    internal static string ContentRoot(IServiceProvider services) => services.GetService<IHostEnvironment>()?.ContentRootPath ?? AppContext.BaseDirectory;

    private static async Task RunAsync(
        IServiceProvider services, JobContext context, ScriptCommand command, string workingDirectory, string? payload, CancellationToken cancellationToken)
    {
        var time = services.GetRequiredService<TimeProvider>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Cronlyn.Scripts");
        var report = Path.Combine(Path.GetTempPath(), $"cronlyn-report-{Guid.NewGuid():N}.json");
        var start = new ProcessStartInfo(command.FileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };
        foreach (var argument in command.Arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (key, value) in command.Environment)
        {
            start.Environment[key] = value;
        }

        start.Environment["CRONLYN_JOB_ID"] = context.JobId.ToString();
        start.Environment["CRONLYN_JOB_NAME"] = context.JobName;
        start.Environment["CRONLYN_ATTEMPT"] = context.Attempt.ToString(CultureInfo.InvariantCulture);
        start.Environment["CRONLYN_REPORT"] = report;

        var arguments = string.Join(' ', command.Arguments);
        LogStarting(logger, command.FileName, arguments);
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception exception)
        {
            throw new CronlynException(
                CronlynErrorCodes.ScriptNotFound,
                $"The command '{command.FileName}' of job '{context.JobName}' could not be started: {exception.Message}. {command.MissingCommandFix}",
                command.MissingCommandFix,
                exception);
        }

        try
        {
            // Started from this flow, so their lines land in this execution's logs (the log sink follows the async flow).
            var tail = new Queue<string>();
            var input = WriteInputAsync(process.StandardInput, payload ?? "null");
            var output = PumpAsync(process.StandardOutput, line => LogOutput(logger, line));
            var error = PumpAsync(process.StandardError, line =>
            {
                LogError(logger, line);
                lock (tail)
                {
                    tail.Enqueue(line);
                    if (tail.Count > StandardErrorTail)
                    {
                        tail.Dequeue();
                    }
                }
            });

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await StopAsync(process, command.StopGracePeriod, time);
            }

            // A child that outlives the script can hold its pipes open: the readers get a grace period, then are left behind.
            using (var drained = new CancellationTokenSource())
            {
                await Task.WhenAny(Task.WhenAll(input, output, error), Task.Delay(command.StopGracePeriod, time, drained.Token));
                await drained.CancelAsync();
            }

            Activity.Current?.SetTag(ExitCodeTag, process.ExitCode);
            ApplyReport(context, report, logger);
            cancellationToken.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
            {
                string lines;
                lock (tail)
                {
                    lines = string.Join('\n', tail);
                }

                throw new CronlynException(
                    CronlynErrorCodes.ScriptExit,
                    $"The script of job '{context.JobName}' exited with code {process.ExitCode}.{(lines.Length > 0 ? $" Last lines of standard error:\n{lines}" : "")}",
                    "Read the job's execution logs for the script's whole output, then fix the script or its input.");
            }
        }
        finally
        {
            // A script still running here is killed with its process tree. The children of a script that has exited, on its own or on SIGTERM,
            // are no longer in its tree (they belong to init now) and are left running: the script must stop them before it exits.
            Kill(process);
            File.Delete(report);
        }
    }

    /// <summary>SIGTERM (Unix), up to the grace period on the registered clock, then a kill of the process tree.</summary>
    private static async Task StopAsync(Process process, TimeSpan grace, TimeProvider time)
    {
        if (!OperatingSystem.IsWindows() && Signals.Terminate(process.Id))
        {
            using var stop = new CancellationTokenSource();
            var exited = process.WaitForExitAsync(stop.Token);
            var winner = await Task.WhenAny(exited, Task.Delay(grace, time, stop.Token));
            await stop.CancelAsync();
            if (winner == exited)
            {
                return;
            }
        }

        Kill(process);
        await process.WaitForExitAsync(CancellationToken.None);
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // It exited between the check and the kill.
        }
    }

    /// <summary>Writes the payload, then closes standard input. A script that exits without reading it breaks the pipe: nothing to do then.</summary>
    private static async Task WriteInputAsync(StreamWriter input, string payload)
    {
        try
        {
            await input.WriteAsync(payload);
            await input.DisposeAsync();
        }
        catch (IOException)
        {
        }
    }

    private static async Task PumpAsync(StreamReader reader, Action<string> onLine)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            onLine(line.Length > MaxLineLength ? line[..MaxLineLength] : line);
        }
    }

    /// <summary>Applies the run report the script wrote, if any, whatever the exit code; an invalid one only logs a warning.</summary>
    private static void ApplyReport(JobContext context, string path, ILogger logger)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || (root.TryGetProperty("summary", out var summary) && summary.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                || (root.TryGetProperty("metrics", out var metrics) && metrics.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)))
            {
                LogInvalidReport(logger, context.JobName);
                return;
            }

            if (summary.ValueKind == JsonValueKind.String)
            {
                context.Summary = summary.GetString();
            }

            if (metrics.ValueKind == JsonValueKind.Object)
            {
                foreach (var metric in metrics.EnumerateObject())
                {
                    if (metric.Value.ValueKind != JsonValueKind.Number)
                    {
                        LogMetricRefused(logger, metric.Name, context.JobName, "its value is not a number");
                        continue;
                    }

                    try
                    {
                        context.SetMetric(metric.Name, metric.Value.GetDouble());
                    }
                    catch (CronlynException exception)
                    {
                        LogMetricRefused(logger, metric.Name, context.JobName, exception.Message);
                    }
                }
            }
        }
        catch (JsonException)
        {
            LogInvalidReport(logger, context.JobName);
        }
    }

    [LoggerMessage(EventId = 1, EventName = "ScriptStarting", Level = LogLevel.Information, Message = "Starting {Command} {Arguments}")]
    private static partial void LogStarting(ILogger logger, string command, string arguments);

    [LoggerMessage(EventId = 2, EventName = "ScriptOutput", Level = LogLevel.Information, Message = "{Line}")]
    private static partial void LogOutput(ILogger logger, string line);

    [LoggerMessage(EventId = 3, EventName = "ScriptError", Level = LogLevel.Warning, Message = "{Line}")]
    private static partial void LogError(ILogger logger, string line);

    [LoggerMessage(EventId = 4, EventName = "ScriptReportInvalid", Level = LogLevel.Warning,
        Message = "The run report of '{JobName}' is not valid JSON of the shape {{\"summary\": string, \"metrics\": {{name: number}}}}: it is ignored.")]
    private static partial void LogInvalidReport(ILogger logger, string jobName);

    [LoggerMessage(EventId = 5, EventName = "ScriptMetricRefused", Level = LogLevel.Warning,
        Message = "The metric '{Metric}' of the run report of '{JobName}' is ignored: {Reason}")]
    private static partial void LogMetricRefused(ILogger logger, string metric, string jobName, string reason);
}

/// <summary>Stops the host at startup when a registered script does not exist, before any job runs.</summary>
internal sealed class ScriptFileCheck(IEnumerable<ScriptFile> scripts, IServiceProvider services) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        var root = ScriptRunner.ContentRoot(services);
        foreach (var script in scripts)
        {
            var path = Path.GetFullPath(script.Path, root);
            if (!File.Exists(path))
            {
                throw new CronlynException(
                    CronlynErrorCodes.ScriptNotFound,
                    $"The script '{path}' of job '{script.JobName}' does not exist.",
                    "Fix the script's path in the job's registration, or deploy the script with the app (a relative path resolves against the content root).");
            }
        }

        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
