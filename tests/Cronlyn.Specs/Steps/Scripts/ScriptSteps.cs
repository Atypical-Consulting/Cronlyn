using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using Reqnroll.UnitTestProvider;

namespace Cronlyn.Specs.Steps.Scripts;

/// <summary>
/// PythonJobs.feature and NodeJobs.feature: real python3 and node processes on the dependency-free scripts of <c>Fixtures/python</c> and
/// <c>Fixtures/node</c>, under the scenario's fake clock. Both features share the script runner, so they share these steps. Scoped to the two
/// features, so their "N seconds pass" moves the clock without waiting for idle (a running script keeps the node busy).
/// </summary>
[Binding]
[Scope(Feature = "Python jobs")]
[Scope(Feature = "Node.js jobs")]
public sealed class ScriptSteps(CronlynTestContext context, IUnitTestRuntimeProvider runtime, FeatureContext feature, ScenarioContext scenario)
{
    private readonly bool _node = feature.FeatureInfo.Title == "Node.js jobs";

    private readonly Dictionary<string, (string Script, List<Action<JobBuilder>> Configure, JsonObject? Payload)> _jobs = [with(StringComparer.Ordinal)];
    private readonly ScriptLogs _logs = new();
    /// <summary>Python: the interpreter, or null for uv. Node.js: <c>NodePath</c>, or null for the default.</summary>
    private string? _interpreter;
    private TimeSpan? _stopGracePeriod;
    private bool _configured;
    private (int Script, int Child)? _pids;
    private Task? _stop;

    private string Fixtures => Path.Combine(AppContext.BaseDirectory, "Fixtures", _node ? "node" : "python");

    [BeforeScenario]
    public void SkipWithoutTheRuntime()
    {
        var executable = _node ? "node" : "python3";
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        if (!path.Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, OperatingSystem.IsWindows() ? executable + ".exe" : executable))))
        {
            runtime.TestIgnore($"{executable} is not on PATH: the {feature.FeatureInfo.Title} scenarios run real {executable} processes.");
        }
    }

    /// <summary>
    /// A scenario that failed while its script ran: kills the script and its child before the nodes stop. Otherwise the runner waits for the
    /// script on the fake clock, which no step moves any more: stopping the node takes its whole real-time shutdown timeout, and both
    /// processes outlive the test run (a script that ignores SIGTERM, or its child, is never killed).
    /// </summary>
    [AfterScenario(Order = 0)]
    public void KillTheScriptOfAFailedScenario()
    {
        if (scenario.TestError is null || _pids is not var (script, child))
        {
            return;
        }

        foreach (var pid in (int[])[script, child])
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.ProcessName.StartsWith(_node ? "node" : "python", StringComparison.OrdinalIgnoreCase)) // not a process that reused the id
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                // Already gone.
            }
        }
    }

    // ------------------------------------------------------------ setup

    [Given(@"^Python jobs use the interpreter ""([^""]+)""$")]
    public void GivenPythonJobsUseTheInterpreter(string interpreter)
    {
        EnsureConfigured();
        _interpreter = interpreter;
    }

    [Given(@"^Node\.js jobs use the executable ""([^""]+)""$")]
    public void GivenNodeJobsUseTheExecutable(string executable) => GivenPythonJobsUseTheInterpreter(executable);

    [Given(@"^Python jobs use the default runner$")]
    public void GivenPythonJobsUseTheDefaultRunner() => _interpreter = null;

    [Given(@"^(?:Python|Node\.js) jobs give a stopped script (\d+) seconds to exit$")]
    public void GivenAStopGracePeriod(int seconds) => _stopGracePeriod = TimeSpan.FromSeconds(seconds);

    /// <summary>The rest of the text describes the fixture; for a script that runs until stopped it says what SIGTERM does (its payload).</summary>
    [Given(@"^an? (?:Python|Node\.js) job ""([^""]+)"" runs the script ""([^""]+)""(.*)$")]
    public void GivenAScriptJob(string name, string script, string behaviour)
    {
        EnsureConfigured();
        var onSigterm = behaviour.Contains("ignores SIGTERM", StringComparison.Ordinal) ? "ignore"
            : behaviour.Contains("keeps running", StringComparison.Ordinal) ? "continue"
            : "exit";
        _jobs[name] = (script, [], RunsUntilStopped(script) ? new JsonObject { ["onSigterm"] = onSigterm } : null);
    }

    [Given(@"^the job ""([^""]+)"" retries (\d+) times$")]
    public void GivenTheJobRetries(string name, int retries)
        => _jobs[name].Configure.Add(job => job.Retry = RetryPolicy.Exponential(1 + retries, TimeSpan.FromSeconds(1)));

    [Given(@"^the job ""([^""]+)"" has a timeout of (\d+) seconds$")]
    public void GivenTheJobHasATimeout(string name, int seconds) => _jobs[name].Configure.Add(job => job.Timeout = TimeSpan.FromSeconds(seconds));

    [Given(@"^the job ""([^""]+)"" is running$")]
    public Task GivenTheJobIsRunning(string name) => StartRunningAsync(name);

    [Given(@"^the job ""([^""]+)"" is running on node ""([^""]+)""$")]
    public async Task GivenTheJobIsRunningOnNode(string name, string node)
    {
        await StartRunningAsync(name);
        (await context.Scheduler.GetJobAsync(context.LastJobId!.Value))!.NodeId.ShouldBe(node);
    }

    // ------------------------------------------------------------ running

    [When(@"^the job ""([^""]+)"" runs$")]
    public async Task WhenTheJobRuns(string name)
    {
        if (RunsUntilStopped(_jobs[name].Script))
        {
            await StartRunningAsync(name);
            return;
        }

        await EnqueueAsync(name, _jobs[name].Payload);
        await context.WaitUntilIdleAsync();
    }

    [When(@"^the job ""([^""]+)"" is enqueued with the payload (\{.*\})$")]
    public Task WhenTheJobIsEnqueuedWithThePayload(string name, string json) => EnqueueAsync(name, JsonNode.Parse(json)!.AsObject(), json);

    [When(@"^(\d+) seconds pass$")]
    public void WhenSecondsPass(int seconds) => context.Clock.Advance(TimeSpan.FromSeconds(seconds));

    /// <summary>After SIGTERM: once the runner waits on the clock for the script to exit, moves the clock past that wait.</summary>
    [When(@"^(\d+) more seconds pass$")]
    public async Task WhenMoreSecondsPass(int seconds)
    {
        var span = TimeSpan.FromSeconds(seconds);
        await context.Clock.TimerAsync(t => t.Due == span && t.IsPending, "the script was sent SIGTERM");
        context.Clock.Advance(span);
    }

    [When(@"^the job ""([^""]+)"" is cancelled$")]
    public async Task WhenTheJobIsCancelled(string name)
    {
        (await context.FindLatestJobAsync(name))!.Id.ShouldBe(context.LastJobId!.Value);
        await context.Scheduler.CancelAsync(context.LastJobId!.Value);
    }

    [When(@"^""([^""]+)"" shuts down and its shutdown timeout elapses$")]
    public async Task WhenTheNodeShutsDown(string name)
    {
        var node = context.Nodes.Single(n => n.Name == name);
        var started = context.Clock.GetUtcNow();
        _stop = node.Host.StopAsync();

        // The node's grace (the host's shutdown timeout, on the fake clock), then the script's (SIGTERM, then the kill).
        var shutdownTimeout = node.Host.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;
        await context.Clock.TimerAsync(t => t.Due == shutdownTimeout && t.ArmedAt == started, "the node is stopping");
        context.Clock.Advance(shutdownTimeout);
        await PassStopGracePeriodAsync();
    }

    [When(@"^the host starts$")]
    public async Task WhenTheHostStarts() => context.LastException = await Should.ThrowAsync<Exception>(context.EnsureStartedAsync());

    // ------------------------------------------------------------ outcome

    [Then(@"^the job is ""([^""]+)""$")]
    public async Task ThenTheJobIs(string state)
    {
        var expected = Enum.Parse<JobState>(state);
        await context.UntilAsync(async () => (await JobAsync()).State == expected, $"the job is {expected}");
    }

    [Then(@"^the attempt fails with code ""([^""]+)""$")]
    public async Task ThenTheAttemptFailsWithCode(string code)
    {
        var attempt = await FirstAttemptAsync();
        attempt.Outcome.ShouldBe(AttemptOutcome.Failed);
        attempt.ErrorCode.ShouldBe(code);
    }

    [Then(@"^the attempt error says the script exited with code (\d+) and contains ""([^""]+)""$")]
    public async Task ThenTheAttemptErrorSaysTheExitCode(int code, string text)
    {
        var message = (await FirstAttemptAsync()).ExceptionMessage.ShouldNotBeNull();
        message.ShouldContain($"exited with code {code}.", Case.Sensitive);
        message.ShouldContain(text, Case.Sensitive);
    }

    [Then(@"^the attempt error names ""([^""]+)"" and says to install uv or set python\.Interpreter$")]
    public async Task ThenTheAttemptErrorNamesTheCommand(string command)
    {
        var message = (await FirstAttemptAsync()).ExceptionMessage.ShouldNotBeNull();
        message.ShouldContain($"'{command}'", Case.Sensitive);
        message.ShouldContain("Install uv", Case.Sensitive);
        message.ShouldContain("set python.Interpreter", Case.Sensitive);
    }

    [Then(@"^the attempt error names ""([^""]+)"" and says to install Node\.js or set node\.NodePath$")]
    public async Task ThenTheAttemptErrorNamesNode(string command)
    {
        var message = (await FirstAttemptAsync()).ExceptionMessage.ShouldNotBeNull();
        message.ShouldContain($"'{command}'", Case.Sensitive);
        message.ShouldContain("Install Node.js", Case.Sensitive);
        message.ShouldContain("set node.NodePath", Case.Sensitive);
    }

    [Then(@"^the attempt error contains ""([^""]+)""$")]
    public async Task ThenTheAttemptErrorContains(string text)
        => (await FirstAttemptAsync()).ExceptionMessage.ShouldNotBeNull().ShouldContain(text, Case.Sensitive);

    [Then(@"^the job is retried$")]
    public async Task ThenTheJobIsRetried()
    {
        (await JobAsync()).State.ShouldBe(JobState.Scheduled);
        (await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value)).Count.ShouldBe(1);
    }

    [Then(@"^the attempt summary is ""([^""]+)""$")]
    public async Task ThenTheAttemptSummaryIs(string summary) => (await FirstAttemptAsync()).Summary.ShouldBe(summary);

    [Then(@"^the attempt metric ""([^""]+)"" is (\d+)$")]
    public async Task ThenTheAttemptMetricIs(string name, int value) => (await FirstAttemptAsync()).Metrics[name].ShouldBe(value);

    [Then(@"^the attempt has no summary and no metrics$")]
    public async Task ThenTheAttemptHasNoReport()
    {
        var attempt = await FirstAttemptAsync();
        attempt.Summary.ShouldBeNull();
        attempt.Metrics.ShouldBeEmpty();
    }

    [Then(@"^the attempt is ""([^""]+)""$")]
    public async Task ThenTheAttemptIs(string outcome)
    {
        var expected = Enum.Parse<AttemptOutcome>(outcome);
        await context.UntilAsync(async () => (await FirstAttemptAsync()).Outcome == expected, $"the attempt is {expected}");
    }

    [Then(@"^the job is released for another node$")]
    public async Task ThenTheJobIsReleased()
    {
        await _stop!;
        (await JobAsync()).State.ShouldBe(JobState.Enqueued);
        (await FirstAttemptAsync()).Outcome.ShouldBe(AttemptOutcome.Released);
    }

    [Then(@"^the released attempt does not count toward the retry policy$")]
    public async Task ThenTheReleasedAttemptDoesNotCount() => (await FirstAttemptAsync()).CountsTowardRetries.ShouldBeFalse();

    [Then(@"^startup fails with code ""([^""]+)""$")]
    public void ThenStartupFailsWithCode(string code) => StartupError().Code.ShouldBe(code);

    [Then(@"^the error names the full path of ""([^""]+)""$")]
    public void ThenTheErrorNamesTheFullPath(string script) => StartupError().Message.ShouldContain($"'{Path.Combine(Fixtures, script)}'", Case.Sensitive);

    // ------------------------------------------------------------ logs and processes

    [Then(@"^the execution logs contain the line (""[^""]*""|'[^']*')$")]
    public Task ThenTheLogsContainTheLine(string quoted) => ThenTheLogsContain(LogLevel.Information, quoted[1..^1]);

    [Then(@"^the execution logs contain the warning line ""([^""]*)""$")]
    public Task ThenTheLogsContainTheWarningLine(string line) => ThenTheLogsContain(LogLevel.Warning, line);

    [Then(@"^the execution logs contain the job id, the job name ""([^""]+)"" and the attempt (\d+)$")]
    public async Task ThenTheLogsContainTheJobIdentity(string name, int attempt)
    {
        await ThenTheLogsContain(LogLevel.Information, $"CRONLYN_JOB_ID={context.LastJobId!.Value}");
        await ThenTheLogsContain(LogLevel.Information, $"CRONLYN_JOB_NAME={name}");
        await ThenTheLogsContain(LogLevel.Information, $"CRONLYN_ATTEMPT={attempt.ToString(CultureInfo.InvariantCulture)}");
    }

    [Then(@"^the execution logs contain a warning that the run report of ""([^""]+)"" is not valid JSON$")]
    public async Task ThenTheLogsContainAnInvalidReportWarning(string name)
        => (await StoredLogsAsync()).ShouldContain(e => e.Level == LogLevel.Warning && e.Message.StartsWith($"The run report of '{name}' is not valid JSON", StringComparison.Ordinal));

    [Then(@"^the process was started with no argument other than the script path$")]
    public async Task ThenTheProcessHadNoOtherArgument()
    {
        var job = await JobAsync();
        await ThenTheLogsContain(LogLevel.Information, $"Starting {_interpreter} {Path.Combine(Fixtures, _jobs[job.JobName].Script)}");
        await ThenTheLogsContain(LogLevel.Information, "argv: []");
    }

    [Then(@"^the process started is ""([^""]+)"" with the arguments ""([^""]+)"", ""([^""]+)"" and the full path of ""([^""]+)""$")]
    public Task ThenTheProcessStartedIs(string command, string first, string second, string script)
        => ThenTheLogsContain(LogLevel.Information, $"Starting {command} {first} {second} {Path.Combine(Fixtures, script)}");

    [Then(@"^the process started is ""([^""]+)"" with the full path of ""([^""]+)"" as its only argument$")]
    public async Task ThenTheProcessStartedHasOnlyTheScriptPath(string command, string script)
    {
        // The runner logs the command and its arguments joined by spaces: the whole line, matched exactly, leaves room for no other argument.
        await ThenTheLogsContain(LogLevel.Information, $"Starting {command} {Path.Combine(Fixtures, script)}");
        if (script.StartsWith("echo-payload", StringComparison.Ordinal))
        {
            await ThenTheLogsContain(LogLevel.Information, "argv: []");
        }
    }

    [Then(@"^the script receives SIGTERM$")]
    public async Task ThenTheScriptReceivesSigterm()
    {
        try
        {
            await _logs.WaitForAsync(e => e.Message == "stopping", "the script printed \"stopping\" on SIGTERM");
        }
        catch (ShouldAssertException exception) when (_pids is var (script, _) && File.Exists($"/proc/{script}/status"))
        {
            // Linux: whether the signal is pending, blocked or caught, which tells a signal never sent from one never handled.
            var status = File.ReadLines($"/proc/{script}/status").Where(l => l.StartsWith("State", StringComparison.Ordinal) || l.StartsWith("Sig", StringComparison.Ordinal) || l.StartsWith("ShdPnd", StringComparison.Ordinal));
            throw new ShouldAssertException($"{exception.Message}\nProcess {script}: {string.Join(", ", status)}", exception);
        }
    }

    [Then(@"^the script's process and its child processes are killed$")]
    [Then(@"^no process of the job is left running$")]
    public async Task ThenTheProcessesAreGone()
    {
        var (script, child) = _pids.ShouldNotBeNull();
        await WaitForExitAsync(script);
        await WaitForExitAsync(child);
    }

    // ------------------------------------------------------------ MCP

    [Given(@"^the MCP server exposes the job ""([^""]+)""$")]
    public void GivenTheMcpServerExposesTheJob(string name)
    {
        context.McpExposedJobs = [name];
        context.AgentPermissions.Add("jobs:write");
    }

    [Given(@"^""([^""]+)"" is a (?:Python|Node\.js) job running the script ""([^""]+)""$")]
    public void GivenIsAScriptJob(string name, string script)
    {
        GivenAScriptJob(name, script, "");
        var path = Path.Combine(Fixtures, script);
        context.McpCronlynConfiguration.Add(cronlyn => _ = _node ? cronlyn.AddNodeJsJob(name, path) : cronlyn.AddPythonJob(name, path));
    }

    [When(@"^an agent calls ""([^""]+)"" for ""([^""]+)"" with the arguments (\{.*\})$")]
    public async Task WhenAnAgentCalls(string tool, string name, string json)
    {
        var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(a => a.Key, a => (object?)a.Value);
        arguments["jobName"] = name;
        context.LastResult = await context.CallMcpToolAsync(tool, arguments);
    }

    [Then(@"^the call is refused with code ""([^""]+)"" naming the member ""([^""]+)""$")]
    public void ThenTheCallIsRefused(string code, string member)
    {
        var result = context.ResultAs<CallToolResult>();
        result.IsError.ShouldBe(true);
        var text = result.StructuredContent?.GetRawText() ?? string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        var error = JsonNode.Parse(text)!.AsObject();
        error["code"]!.GetValue<string>().ShouldBe(code);
        error["message"]!.GetValue<string>().ShouldContain($"'{member}'", Case.Sensitive);
    }

    [Then(@"^no job is created$")]
    public async Task ThenNoJobIsCreated()
    {
        foreach (var name in _jobs.Keys)
        {
            (await context.FindLatestJobAsync(name)).ShouldBeNull();
        }
    }

    // ------------------------------------------------------------ helpers

    private void EnsureConfigured()
    {
        if (_configured)
        {
            return;
        }

        _configured = true;
        context.ServiceConfiguration.Add(services => services.AddSingleton<ILoggerProvider>(_logs));
        context.CronlynConfiguration.Add(cronlyn =>
        {
            if (_node)
            {
                cronlyn.AddNodeJs(node =>
                {
                    node.NodePath = _interpreter ?? node.NodePath;
                    node.StopGracePeriod = _stopGracePeriod ?? node.StopGracePeriod;
                });
                foreach (var (name, (script, configure, _)) in _jobs)
                {
                    cronlyn.AddNodeJsJob(name, Path.Combine(Fixtures, script), job => configure.ForEach(c => c(job)));
                }

                return;
            }

            cronlyn.AddPython(python =>
            {
                python.Interpreter = _interpreter;
                if (_stopGracePeriod is { } grace)
                {
                    python.StopGracePeriod = grace;
                }
            });
            foreach (var (name, (script, configure, _)) in _jobs)
            {
                cronlyn.AddPythonJob(name, Path.Combine(Fixtures, script), job => configure.ForEach(c => c(job)));
            }
        });
    }

    private static bool RunsUntilStopped(string script) => script is "sleep_forever.py" or "wait-forever.mjs";

    private async Task EnqueueAsync(string name, JsonObject? payload, string? json = null)
    {
        await context.EnsureStartedAsync();
        JsonElement? element = json is not null ? JsonElement.Parse(json) : payload is null ? null : JsonSerializer.SerializeToElement(payload);
        context.LastJobId = await context.Scheduler.EnqueueAsync(name, element);
    }

    /// <summary>Enqueues a job whose script runs until stopped and returns once the script printed its process ids: it is running, waiting to be stopped.</summary>
    private async Task StartRunningAsync(string name)
    {
        await EnqueueAsync(name, _jobs[name].Payload);
        using var kick = new CancellationTokenSource();

        // WaitUntilIdleAsync makes the engine pick the job up at once; it never returns while the script runs, so it is cancelled after.
        var idle = context.FirstNode.Scheduler.WaitUntilIdleAsync(kick.Token);
        var ready = await _logs.WaitForAsync(e => e.Message.StartsWith("pids: ", StringComparison.Ordinal), "the script is running");
        await kick.CancelAsync();
        await Task.WhenAny(idle);
        var pids = ready.Message["pids: ".Length..].Split(' ').Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        _pids = (pids[0], pids[1]);
    }

    /// <summary>Once the runner waits for the script to exit after SIGTERM (its timer armed on the fake clock), moves the clock past it.</summary>
    private async Task PassStopGracePeriodAsync()
    {
        var grace = _stopGracePeriod ?? TimeSpan.FromSeconds(10);
        await context.Clock.TimerAsync(t => t.Due == grace && t.IsPending, "the script was sent SIGTERM");
        context.Clock.Advance(grace);
    }

    private async Task ThenTheLogsContain(LogLevel level, string line)
    {
        // Printed by the process (in the logs as they happen), then, once the attempt ended, stored with it (get_execution_logs, the dashboard).
        await _logs.WaitForAsync(e => e.Level == level && e.Message == line, $"the {level} line \"{line}\"");
        if ((await JobAsync()).State != JobState.Running)
        {
            (await StoredLogsAsync()).ShouldContain(e => e.Level == level && e.Message == line);
        }
    }

    private Task<IReadOnlyList<ExecutionLogEntry>> StoredLogsAsync() => context.JobStorage.GetLogsAsync(context.LastJobId!.Value);

    private async Task<JobExecution> JobAsync() => (await context.Scheduler.GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull();

    private async Task<JobAttempt> FirstAttemptAsync()
        => (await context.JobStorage.GetAttemptsAsync(context.LastJobId!.Value)).ShouldHaveSingleItem();

    private CronlynException StartupError() => context.LastException switch
    {
        CronlynException exception => exception,
        AggregateException { InnerExceptions: [CronlynException exception] } => exception,
        var other => throw new ShouldAssertException($"Startup did not fail with a CronlynException: {other}"),
    };

    private static async Task WaitForExitAsync(int pid)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return; // already gone
        }

        using (process)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
        }
    }

    /// <summary>Every log line of the scenario's nodes, as it is written; a step can wait for one.</summary>
    private sealed class ScriptLogs : ILoggerProvider
    {
        private readonly List<LogLine> _lines = [];
        private readonly List<(Func<LogLine, bool> Match, TaskCompletionSource<LogLine> Found)> _waiters = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public async Task<LogLine> WaitForAsync(Func<LogLine, bool> match, string because)
        {
            TaskCompletionSource<LogLine> found = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lines)
            {
                if (_lines.FirstOrDefault(match) is { } line)
                {
                    return line;
                }

                _waiters.Add((match, found));
            }

            try
            {
                return await found.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException exception)
            {
                throw new ShouldAssertException($"Timed out waiting for {because}. Lines: {string.Join(" | ", Snapshot())}", exception);
            }
        }

        private string[] Snapshot()
        {
            lock (_lines)
            {
                return [.. _lines.Select(l => $"{l.Level}: {l.Message}")];
            }
        }

        private void Add(LogLine line)
        {
            lock (_lines)
            {
                _lines.Add(line);
                foreach (var waiter in _waiters.Where(w => w.Match(line)).ToList())
                {
                    _waiters.Remove(waiter);
                    waiter.Found.TrySetResult(line);
                }
            }
        }

        public void Dispose()
        {
        }

        private sealed class Logger(ScriptLogs logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => logs.Add(new LogLine(logLevel, formatter(state, exception)));
        }
    }

    private sealed record LogLine(LogLevel Level, string Message);
}
