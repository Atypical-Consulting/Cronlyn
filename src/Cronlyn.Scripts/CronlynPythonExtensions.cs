using Cronlyn.Scripts;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn;

/// <summary>Registers Python jobs: a Python script run as a job, one supervised process per execution.</summary>
public static class CronlynPythonExtensions
{
    private const string MissingCommandFix = "Install uv (https://docs.astral.sh/uv/) on the host, or set python.Interpreter to a Python executable in cronlyn.AddPython.";

    /// <summary>Sets how the app's Python jobs run their scripts: with <c>uv run --script</c> (the default) or an interpreter.</summary>
    public static CronlynBuilder AddPython(this CronlynBuilder cronlyn, Action<PythonOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(cronlyn);
        var options = new PythonOptions();
        configure?.Invoke(options);
        cronlyn.Services.AddSingleton(options);
        return cronlyn;
    }

    /// <summary>
    /// Registers a job that runs a Python script, with the job's payload as JSON on standard input. Enqueue it by name. A relative path resolves
    /// against the content root; a script that does not exist stops the host at startup with <c>CRN-SCRIPT-NOT-FOUND</c>.
    /// </summary>
    public static CronlynBuilder AddPythonJob(this CronlynBuilder cronlyn, string name, string scriptPath, Action<JobBuilder>? configure = null)
        => ScriptRunner.AddJob(cronlyn, name, scriptPath, configure, (services, fullPath) =>
        {
            var python = services.GetService<PythonOptions>() ?? new PythonOptions();
            return python.Interpreter is { } interpreter
                ? new ScriptCommand(interpreter, [fullPath], python.StopGracePeriod, MissingCommandFix, PythonEnvironment)
                : new ScriptCommand(python.UvPath, ["run", "--script", fullPath], python.StopGracePeriod, MissingCommandFix, PythonEnvironment);
        });

    // Python buffers standard output in blocks when it is a pipe: unbuffered, each line reaches the execution logs as it is printed.
    private static readonly Dictionary<string, string> PythonEnvironment = new(StringComparer.Ordinal) { ["PYTHONUNBUFFERED"] = "1" };
}
