using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Cronlyn.Chaos;

/// <summary>One execution event from a node's ledger file: S (started), E (ended), C (cancelled).</summary>
public sealed record LedgerEvent(char Kind, string JobId, int Attempt, string Node, long Ms, string JobName, string Key);

public sealed record JobLine(string Id, string Name, string State, int Attempt, string Node, string OccurrenceKey, string IdempotencyKey);

public sealed record AttemptLine(string JobId, int Number, string Node, string Outcome, bool CountsTowardRetries, long? FinishedMs);

public sealed record Report(IReadOnlyList<JobLine> Jobs, IReadOnlyList<AttemptLine> Attempts, IReadOnlyDictionary<string, string> Nodes);

/// <summary>
/// One fresh storage (a new database, or an emptied Redis database) and the worker processes running on it.
/// Each node writes its ledger to its own file; <see cref="Ledger"/> reads them all.
/// </summary>
public sealed class Cluster : IAsyncDisposable
{
    private static readonly string WorkerDll = Path.Combine(
        AppContext.BaseDirectory.Replace($"{Path.DirectorySeparatorChar}Cronlyn.Chaos{Path.DirectorySeparatorChar}bin", $"{Path.DirectorySeparatorChar}Cronlyn.Chaos.Worker{Path.DirectorySeparatorChar}bin", StringComparison.Ordinal),
        "Cronlyn.Chaos.Worker.dll");

    private static int _redisDatabase = -1;
    private readonly List<Node> _nodes = [];
    private readonly string _ledger;
    private readonly string _logs;

    private Cluster(string provider, Server server, string connectionString)
    {
        Provider = provider;
        Server = server;
        ConnectionString = connectionString;
        Directory = System.IO.Directory.CreateTempSubdirectory("cronlyn-chaos-").FullName;
        _ledger = System.IO.Directory.CreateDirectory(Path.Combine(Directory, "ledger")).FullName;
        _logs = System.IO.Directory.CreateDirectory(Path.Combine(Directory, "logs")).FullName;
    }

    public string Provider { get; }
    public Server Server { get; }
    public string ConnectionString { get; }
    public string Directory { get; }
    public IReadOnlyList<Node> Nodes => _nodes;

    public static async Task<Cluster> CreateAsync(string provider)
    {
        var allowed = Environment.GetEnvironmentVariable("CRONLYN_CHAOS_PROVIDERS");
        if (allowed is not null && !allowed.Split(',').Contains(provider))
        {
            throw SkipException.ForSkip($"{provider} is not in CRONLYN_CHAOS_PROVIDERS.");
        }

        if (!File.Exists(WorkerDll))
        {
            throw SkipException.ForSkip($"The chaos worker is not built at {WorkerDll}.");
        }

        var server = await Infrastructure.ServerAsync(provider);
        string connectionString;
        if (provider == "Redis")
        {
            // ponytail: 16 logical databases in rotation; fine while chaos tests run one at a time.
            connectionString = $"{server.ConnectionString},defaultDatabase={(Interlocked.Increment(ref _redisDatabase) % 15) + 1}";
        }
        else
        {
            var builder = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = server.ConnectionString };
            builder["Database"] = "chaos_" + Guid.NewGuid().ToString("N")[..12];
            connectionString = builder.ConnectionString;
        }

        var cluster = new Cluster(provider, server, connectionString);
        await cluster.RunAsync("init");
        return cluster;
    }

    /// <summary>Runs a worker command to completion and returns its output.</summary>
    public async Task<string> RunAsync(string command, params string[] options)
    {
        using var process = Process.Start(StartInfo(command, ConnectionString, options))!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var text = await output + await error;
        return process.ExitCode == 0 ? text : throw new InvalidOperationException($"worker {command} exited with {process.ExitCode}:\n{text}");
    }

    /// <summary>Enqueues in a separate process; returns (elapsed ms, errors) from its ENQUEUED line, and the whole output.</summary>
    public async Task<(long Ms, int Errors, string Output)> EnqueueAsync(params string[] options)
    {
        var output = await RunAsync("enqueue", options);
        var line = output.Split('\n').Single(l => l.StartsWith("ENQUEUED ", StringComparison.Ordinal)).Split(' ');
        return (long.Parse(line[2], CultureInfo.InvariantCulture), int.Parse(line[3], CultureInfo.InvariantCulture), output);
    }

    /// <summary>Starts a node and waits until it is running.</summary>
    public async Task<Node> StartAsync(string name, string? connectionString = null, params string[] options)
    {
        var process = Process.Start(StartInfo("run", connectionString ?? ConnectionString, [$"node={name}", $"ledger={_ledger}", .. options]))!;
        var node = new Node(name, process, Path.Combine(_logs, name + ".out"));
        lock (_nodes)
        {
            _nodes.Add(node);
        }

        var ready = Stopwatch.StartNew();
        while (!node.Output.Contains("READY", StringComparison.Ordinal))
        {
            if (process.HasExited || ready.Elapsed > TimeSpan.FromSeconds(60))
            {
                throw new InvalidOperationException($"Node {name} did not start:\n{node.Output}");
            }

            await Task.Delay(50);
        }

        return node;
    }

    public IReadOnlyList<LedgerEvent> Ledger()
    {
        var events = new List<LedgerEvent>();
        foreach (var file in System.IO.Directory.GetFiles(_ledger, "*.log"))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var f = line.Split(' ');
                if (f.Length == 7 && long.TryParse(f[4], CultureInfo.InvariantCulture, out var ms))
                {
                    events.Add(new LedgerEvent(f[0][0], f[1], int.Parse(f[2], CultureInfo.InvariantCulture), f[3], ms, f[5], f[6]));
                }
            }
        }

        return events;
    }

    /// <summary>How many distinct jobs (optionally of one name) have an E event.</summary>
    public int Ended(string? jobName = null)
        => Ledger().Where(e => e.Kind == 'E' && (jobName is null || e.JobName == jobName)).Select(e => e.JobId).Distinct().Count();

    public async Task<Report> ReportAsync()
    {
        var jobs = new List<JobLine>();
        var attempts = new List<AttemptLine>();
        var nodes = new Dictionary<string, string>();
        foreach (var line in (await RunAsync("report")).Split('\n', StringSplitOptions.TrimEntries))
        {
            var f = line.Split(' ');
            switch (f[0])
            {
                case "JOB":
                    jobs.Add(new JobLine(f[1], f[2], f[3], int.Parse(f[4], CultureInfo.InvariantCulture), f[5], f[6], f[7]));
                    break;
                case "ATT":
                    attempts.Add(new AttemptLine(f[1], int.Parse(f[2], CultureInfo.InvariantCulture), f[3], f[4], bool.Parse(f[5]), long.TryParse(f[6], CultureInfo.InvariantCulture, out var finished) ? finished : null));
                    break;
                case "NODE":
                    nodes[f[1]] = f[2];
                    break;
            }
        }

        return new Report(jobs, attempts, nodes);
    }

    public static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout, Func<string> describe)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout)
            {
                throw new ShouldAssertException($"Timed out after {timeout.TotalSeconds:F0} s waiting for: {describe()}");
            }

            await Task.Delay(250);
        }
    }

    /// <summary>SIGTERMs every running node and waits for them; returns their STATS lines.</summary>
    public async Task<IReadOnlyList<string>> StopAllAsync()
    {
        var running = _nodes.Where(n => !n.Process.HasExited).ToList();
        foreach (var node in running)
        {
            node.Terminate();
        }

        foreach (var node in running)
        {
            await node.WaitForExitAsync(TimeSpan.FromSeconds(60));
        }

        return [.. running.Select(n => $"{n.Name}: {n.Stats}")];
    }

    /// <summary>For a timeout message: the jobs not Succeeded, their attempts and ledger events, then the nodes' warnings and errors.</summary>
    public string Diagnose()
    {
        var report = ReportAsync().GetAwaiter().GetResult();
        var ledger = Ledger();
        var unfinished = report.Jobs.Where(j => j.State != "Succeeded").Take(10).SelectMany(j => new[] { $"{j}" }
            .Concat(report.Attempts.Where(a => a.JobId == j.Id).Select(a => $"  {a}"))
            .Concat(ledger.Where(e => e.JobId == j.Id).Select(e => $"  {e}")));
        return $"{string.Join('\n', unfinished)}\nnodes: {string.Join(", ", report.Nodes)}\n{Logs()}";
    }

    /// <summary>The nodes' warnings and errors (stdout of every node), for a failure message.</summary>
    public string Logs(int maxLines = 40)
        => string.Join('\n', _nodes.SelectMany(n => n.Output.Split('\n').Where(l => l.Contains("warn", StringComparison.Ordinal) || l.Contains("fail", StringComparison.Ordinal) || l.Contains("crit", StringComparison.Ordinal)).Select(l => $"[{n.Name}] {l}")).Take(maxLines));

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes.Where(n => !n.Process.HasExited))
        {
            node.Kill();
        }

        foreach (var node in _nodes)
        {
            await node.Process.WaitForExitAsync();
            node.Process.Dispose();
        }
    }

    private ProcessStartInfo StartInfo(string command, string connectionString, IEnumerable<string> options)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add(WorkerDll);
        info.ArgumentList.Add(command);
        info.ArgumentList.Add($"provider={Provider}");
        info.ArgumentList.Add($"conn={connectionString}");
        foreach (var option in options)
        {
            info.ArgumentList.Add(option);
        }

        return info;
    }
}

/// <summary>A worker process running a node. Its stdout and stderr are kept in memory and in a file.</summary>
public sealed class Node
{
    private readonly StringBuilder _output = new();

    public Node(string name, Process process, string logFile)
    {
        Name = name;
        Process = process;
        var log = new StreamWriter(logFile) { AutoFlush = true };
        void Append(object _, DataReceivedEventArgs e)
        {
            if (e.Data is null)
            {
                return;
            }

            lock (_output)
            {
                _output.AppendLine(e.Data);
                log.WriteLine(e.Data);
            }
        }
        process.OutputDataReceived += Append;
        process.ErrorDataReceived += Append;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    public string Name { get; }
    public Process Process { get; }
    public DateTimeOffset? KilledAt { get; private set; }

    public string Output
    {
        get
        {
            lock (_output)
            {
                return _output.ToString();
            }
        }
    }

    public string Stats => Output.Split('\n').LastOrDefault(l => l.StartsWith("STATS", StringComparison.Ordinal))?.Trim() ?? "(no stats)";

    /// <summary>SIGKILL: the process dies at once, without any cleanup.</summary>
    public void Kill()
    {
        KilledAt = DateTimeOffset.UtcNow;
        Process.Kill();
    }

    /// <summary>SIGTERM: the host's graceful shutdown.</summary>
    public void Terminate() => _ = kill(Process.Id, 15);

    public async Task<TimeSpan> WaitForExitAsync(TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(timeout);
        await Process.WaitForExitAsync(cts.Token);
        return watch.Elapsed;
    }

    [DllImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int kill(int pid, int sig);
}
