using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Cronlyn.Chaos;

namespace Cronlyn.Benchmarks;

/// <summary>
/// End-to-end throughput and latency with N node processes on one storage, on the real clock. It drives a worker executable through the
/// chaos worker's command line (<c>init</c>, <c>enqueue</c>, <c>run</c>), reads what ran from the nodes' ledger files, and appends one result
/// to <c>benchmarks/results/load.jsonl</c> and <c>load.md</c>. Any scheduler can be measured with a worker that speaks the same protocol
/// (see benchmarks/README.md).
/// </summary>
internal static class LoadHarness
{
    public static string RepositoryRoot { get; } = FindRoot();

    public static async Task<int> RunAsync(string[] args)
    {
        var o = args.Select(a => a.Split('=', 2)).ToDictionary(a => a[0], a => a.Length > 1 ? a[1] : "");
        string Opt(string key, string fallback) => o.GetValueOrDefault(key, fallback);
        int Int(string key, int fallback) => int.Parse(Opt(key, fallback.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);

        var provider = Opt("provider", "PostgreSQL");
        var nodes = Int("nodes", 4);
        var jobs = Int("jobs", 3000);
        var ms = Int("ms", 10);
        var workers = Int("workers", 20);
        var job = Opt("job", "short");
        // backlog: enqueue everything, then start the nodes; live: start the nodes, then enqueue; fanout: one fan-out of `jobs` branches into a
        // merge job that takes counts, then start the nodes, until the merge job runs
        var mode = Opt("mode", "backlog");
        var worker = Opt("worker", DefaultWorker());
        var label = Opt("label", "cronlyn");
        var timeout = TimeSpan.FromSeconds(Int("timeout", 600));
        string[] jobOptions = [$"job={job}", $"ms={ms}", .. o.TryGetValue("keys", out var keys) ? new[] { $"keys={keys}" } : []];
        string[] nodeOptions = [$"workers={workers}", .. o.TryGetValue("limit", out var limit) ? new[] { $"limit={limit}" } : [], .. mode == "fanout" ? ["fanout=1"] : Array.Empty<string>()];

        if (!File.Exists(worker))
        {
            Console.Error.WriteLine($"Worker not found at {worker}: build it (dotnet build -c Release) or pass worker=path.");
            return 1;
        }

        if (o.GetValueOrDefault("rcsi") == "1")
        {
            label += "+rcsi";
        }

        Console.WriteLine($"load: {label} {provider} nodes={nodes} workers={workers} jobs={jobs} job={job} ms={ms} mode={mode}");
        var directory = Directory.CreateTempSubdirectory("cronlyn-load-").FullName;
        var connection = await FreshStorageAsync(provider, directory);
        var ledger = Directory.CreateDirectory(Path.Combine(directory, "ledger")).FullName;
        await RunToEndAsync(worker, "init", provider, connection, o.TryGetValue("rcsi", out var rcsi) ? [$"rcsi={rcsi}"] : []);

        var processes = new List<(string Name, Process Process, System.Text.StringBuilder Output)>();
        var enqueueLine = "";
        var enqueuedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            if (mode is "backlog" or "fanout")
            {
                enqueueLine = await EnqueueAsync();
            }

            for (var i = 0; i < nodes; i++)
            {
                processes.Add(Start(worker, "run", provider, connection, [$"node=n{i}", $"ledger={ledger}", .. nodeOptions]));
            }

            foreach (var (name, process, output) in processes)
            {
                await WaitUntilAsync(() => Text(output).Contains("READY", StringComparison.Ordinal) || process.HasExited, TimeSpan.FromSeconds(60));
                if (process.HasExited)
                {
                    throw new InvalidOperationException($"node {name} exited:\n{Text(output)}");
                }
            }

            if (mode == "live")
            {
                enqueueLine = await EnqueueAsync();
            }

            await WaitUntilAsync(
                () => mode == "fanout" ? Read(ledger).Any(e => e.Kind == 'M') : Read(ledger).Where(e => e.Kind == 'E').Select(e => e.JobId).Distinct().Count() >= jobs,
                timeout);
        }
        finally
        {
            foreach (var (_, process, _) in processes.Where(p => !p.Process.HasExited))
            {
                _ = kill(process.Id, 15); // SIGTERM: graceful stop, the node prints its claim statistics
            }

            foreach (var (_, process, _) in processes)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                await process.WaitForExitAsync(cts.Token);
            }
        }

        if (mode == "fanout")
        {
            // Measured from the fan-out's enqueue to the merge job's start; the fan-in rows are those the fan-in check's executions read.
            var merged = Read(ledger).Single(e => e.Kind == 'M');
            var checks = processes.Sum(p => FanIn(Text(p.Output), "checks"));
            var rows = processes.Sum(p => FanIn(Text(p.Output), "rows"));
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"FANOUT {label} {provider} nodes={nodes} workers={workers} branches={jobs} ms={ms} enqueue_ms={enqueueLine.Split(' ')[2]} settled_s={(merged.Ms - enqueuedAt) / 1000.0:F1} fanin_checks={checks} fanin_rows={rows}"));
            Directory.Delete(directory, recursive: true);
            return 0;
        }

        var events = Read(ledger);
        var starts = events.Where(e => e.Kind == 'S').ToList();
        var ends = events.Where(e => e.Kind == 'E').ToList();
        var span = (ends.Max(e => e.Ms) - starts.Min(e => e.Ms)) / 1000.0;
        var latency = starts.GroupBy(e => e.JobId).Select(g => (double)(g.Min(e => e.Ms) - CreatedMs(g.Key))).Order().ToArray();
        var stats = processes.Select(p => Text(p.Output).Split('\n').LastOrDefault(l => l.StartsWith("STATS", StringComparison.Ordinal))?.Trim() ?? "").ToList();
        var claims = stats.Select(ParseClaims).Where(c => c.Count > 0).ToList();
        var result = new LoadResult
        {
            At = DateTimeOffset.UtcNow,
            Label = label,
            Provider = provider,
            Mode = mode,
            Nodes = nodes,
            Workers = workers,
            Jobs = jobs,
            Job = job,
            JobMs = ms,
            EnqueuePerSecond = enqueueLine.Split(' ') is [_, var count, var elapsed, ..] && long.TryParse(elapsed, CultureInfo.InvariantCulture, out var e) && e > 0 ? Math.Round(long.Parse(count, CultureInfo.InvariantCulture) * 1000.0 / e) : 0,
            JobsPerSecond = Math.Round(jobs / span, 1),
            SpanSeconds = Math.Round(span, 2),
            LatencyP50Ms = Percentile(latency, 0.50),
            LatencyP95Ms = Percentile(latency, 0.95),
            LatencyP99Ms = Percentile(latency, 0.99),
            ClaimCalls = claims.Sum(c => c.Count),
            ClaimAvgMs = claims.Count == 0 ? 0 : Math.Round(claims.Sum(c => c.Avg * c.Count) / claims.Sum(c => c.Count), 1),
            ClaimP99Ms = claims.Count == 0 ? 0 : claims.Max(c => c.P99),
            Duplicates = starts.GroupBy(e => e.JobId).Count(g => g.Count() > 1),
            Machine = $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}, {Environment.ProcessorCount} cores, .NET {Environment.Version}",
        };

        var json = JsonSerializer.Serialize(result);
        Console.WriteLine(json);
        foreach (var line in stats)
        {
            Console.WriteLine($"  {line}");
        }

        var results = Directory.CreateDirectory(BenchConfigs.Results).FullName;
        await File.AppendAllTextAsync(Path.Combine(results, "load.jsonl"), json + "\n");
        var markdown = Path.Combine(results, "load.md");
        if (!File.Exists(markdown))
        {
            await File.WriteAllTextAsync(markdown,
                "| when (UTC) | label | provider | mode | nodes x workers | jobs | job | jobs/s | latency p50/p95/p99 ms | claim calls | claim avg/p99 ms | duplicates |\n"
                + "| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |\n");
        }

        await File.AppendAllTextAsync(markdown, string.Create(CultureInfo.InvariantCulture,
            $"| {result.At:yyyy-MM-dd HH:mm} | {label} | {provider} | {mode} | {nodes} x {workers} | {jobs} | {job} {ms} ms | {result.JobsPerSecond} | {result.LatencyP50Ms}/{result.LatencyP95Ms}/{result.LatencyP99Ms} | {result.ClaimCalls} | {result.ClaimAvgMs}/{result.ClaimP99Ms} | {result.Duplicates} |\n"));
        Directory.Delete(directory, recursive: true);
        return 0;

        async Task<string> EnqueueAsync()
            => (await RunToEndAsync(worker, "enqueue", provider, connection, [$"count={jobs}", "parallel=16", .. jobOptions, .. mode == "fanout" ? ["fanout=1"] : Array.Empty<string>()]))
                .Split('\n').Single(l => l.StartsWith("ENQUEUED ", StringComparison.Ordinal)).Trim();
    }

    /// <summary>A new database on the chaos suite's server (or the next Redis logical database), so every run starts empty.</summary>
    private static async Task<string> FreshStorageAsync(string provider, string directory)
    {
        if (provider == "SQLite")
        {
            // A new file in the run's directory, deleted with it; the busy timeout lets the node processes wait for each other's writes.
            return $"Data Source={Path.Combine(directory, "cronlyn-load.db")};Default Timeout=60";
        }

        var server = await Infrastructure.ServerAsync(provider);
        if (provider == "Redis")
        {
            return $"{server.ConnectionString},defaultDatabase={Random.Shared.Next(1, 16)}";
        }

        var builder = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = server.ConnectionString };
        builder["Database"] = "load_" + Guid.NewGuid().ToString("N")[..12];
        return builder.ConnectionString;
    }

    /// <summary>A node's fan-in count from its STATS line (<c>fanin checks=N rows=M</c>).</summary>
    private static long FanIn(string output, string name)
        => output.Split('\n').LastOrDefault(l => l.StartsWith("STATS", StringComparison.Ordinal)) is { } stats
           && stats.Split(' ').FirstOrDefault(p => p.StartsWith(name + "=", StringComparison.Ordinal)) is { } pair
            ? long.Parse(pair[(name.Length + 1)..], CultureInfo.InvariantCulture)
            : 0;

    /// <summary>The job id is a Guid v7: its first 48 bits are the creation time in Unix milliseconds.</summary>
    private static long CreatedMs(string jobId) => Convert.ToInt64(jobId[..12], 16);

    private static double Percentile(double[] sorted, double p) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * p))];

    /// <summary>The <c>hit=</c> part of a node's <c>STATS acquire hit=N avg= p50= p99= max=</c> line.</summary>
    private static (int Count, double Avg, double P99) ParseClaims(string stats)
    {
        var fields = stats.Split(' ').Select(f => f.Split('=', 2)).Where(f => f.Length == 2).ToList();
        var hit = fields.FindIndex(f => f[0] == "hit");
        if (hit < 0 || !int.TryParse(fields[hit][1], CultureInfo.InvariantCulture, out var count) || count == 0)
        {
            return (0, 0, 0);
        }

        double Get(string key) => double.Parse(fields.Skip(hit).First(f => f[0] == key)[1], CultureInfo.InvariantCulture);
        return (count, Get("avg"), Get("p99"));
    }

    private static List<(char Kind, string JobId, long Ms)> Read(string ledger)
    {
        var events = new List<(char, string, long)>();
        foreach (var file in Directory.GetFiles(ledger, "*.log"))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var f = line.Split(' ');
                if (f.Length >= 5 && long.TryParse(f[4], CultureInfo.InvariantCulture, out var ms))
                {
                    events.Add((f[0][0], f[1], ms));
                }
            }
        }

        return events;
    }

    private static async Task<string> RunToEndAsync(string worker, string command, string provider, string connection, params string[] options)
    {
        var (_, process, output) = Start(worker, command, provider, connection, options);
        await process.WaitForExitAsync();
        await Task.Delay(100); // the last output lines
        return process.ExitCode == 0 ? Text(output) : throw new InvalidOperationException($"worker {command} exited with {process.ExitCode}:\n{Text(output)}");
    }

    private static (string Name, Process Process, System.Text.StringBuilder Output) Start(string worker, string command, string provider, string connection, IEnumerable<string> options)
    {
        var info = new ProcessStartInfo(worker.EndsWith(".dll", StringComparison.Ordinal) ? "dotnet" : worker)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (worker.EndsWith(".dll", StringComparison.Ordinal))
        {
            info.ArgumentList.Add(worker);
        }

        foreach (var argument in (string[])[command, $"provider={provider}", $"conn={connection}", .. options])
        {
            info.ArgumentList.Add(argument);
        }

        var process = Process.Start(info)!;
        var output = new System.Text.StringBuilder();
        void Append(object _, DataReceivedEventArgs e)
        {
            if (e.Data is not null)
            {
                lock (output)
                {
                    output.AppendLine(e.Data);
                }
            }
        }
        process.OutputDataReceived += Append;
        process.ErrorDataReceived += Append;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return (options.FirstOrDefault(a => a.StartsWith("node=", StringComparison.Ordinal))?[5..] ?? command, process, output);
    }

    private static string Text(System.Text.StringBuilder output)
    {
        lock (output)
        {
            return output.ToString();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout)
            {
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:F0} s.");
            }

            await Task.Delay(100);
        }
    }

    /// <summary>The chaos worker built next to this project, in the same configuration.</summary>
    private static string DefaultWorker()
    {
        var separator = Path.DirectorySeparatorChar;
        return Path.Combine(
            AppContext.BaseDirectory.Replace($"{separator}benchmarks{separator}Cronlyn.Benchmarks{separator}bin", $"{separator}tests{separator}Cronlyn.Chaos.Worker{separator}bin", StringComparison.Ordinal),
            "Cronlyn.Chaos.Worker.dll");
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Cronlyn.slnx")))
            {
                return directory.FullName;
            }
        }

        return Directory.GetCurrentDirectory();
    }

    [DllImport("libc", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int kill(int pid, int sig);
}

internal sealed record LoadResult
{
    public DateTimeOffset At { get; init; }
    public string Label { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Mode { get; init; } = "";
    public int Nodes { get; init; }
    public int Workers { get; init; }
    public int Jobs { get; init; }
    public string Job { get; init; } = "";
    public int JobMs { get; init; }
    public double EnqueuePerSecond { get; init; }
    public double JobsPerSecond { get; init; }
    public double SpanSeconds { get; init; }
    public double LatencyP50Ms { get; init; }
    public double LatencyP95Ms { get; init; }
    public double LatencyP99Ms { get; init; }
    public int ClaimCalls { get; init; }
    public double ClaimAvgMs { get; init; }
    public double ClaimP99Ms { get; init; }
    public int Duplicates { get; init; }
    public string Machine { get; init; } = "";
}
