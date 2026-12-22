using System.Globalization;

namespace Cronlyn.Chaos;

/// <summary>
/// The delivery guarantees of execution.md and storage-and-clustering.md, checked on the real clock with several worker processes per storage.
/// Each test reads the nodes' ledgers (what really ran, where and when) and the storage's final state (what Cronlyn recorded).
/// </summary>
[Trait("Category", "infra")]
[Trait("Category", "slow")]
public sealed class ChaosTests
{
    private static readonly string ResultsFile = Path.Combine(Path.GetTempPath(), "cronlyn-chaos-results.txt");

    public static TheoryData<string> Providers => ["PostgreSQL", "SQL Server", "MySQL", "Redis"];

    /// <summary>(a) N nodes, thousands of short jobs: every job runs, exactly once, none is lost.</summary>
    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Every_job_runs_exactly_once_across_nodes(string provider)
    {
        const int jobs = 1500;
        await using var cluster = await Cluster.CreateAsync(provider);
        var enqueue = await cluster.EnqueueAsync($"count={jobs}", "ms=10", "parallel=16");
        enqueue.Errors.ShouldBe(0);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => cluster.StartAsync($"a{i}")));
        await Cluster.WaitForAsync(() => cluster.Ended() >= jobs, TimeSpan.FromSeconds(240), () => $"{cluster.Ended()}/{jobs} jobs ended\n{cluster.Diagnose()}");
        await Task.Delay(2000, TestContext.Current.CancellationToken); // a duplicate would show up now
        var stats = await cluster.StopAllAsync();

        var ledger = cluster.Ledger();
        var report = await cluster.ReportAsync();
        var starts = ledger.Where(e => e.Kind == 'S').GroupBy(e => e.JobId).ToList();
        var twice = starts.Where(g => g.Count() > 1).ToList();
        var span = (ledger.Max(e => e.Ms) - ledger.Min(e => e.Ms)) / 1000.0;
        Record(provider, "a.exactly-once", $"jobs={jobs} enqueue={jobs * 1000.0 / enqueue.Ms:F0}/s run={jobs / span:F0}/s span={span:F1}s duplicates={twice.Count} lost={jobs - report.Jobs.Count(j => j.State == "Succeeded")}", stats);

        twice.Select(g => $"{g.Key} ran {g.Count()} times on {string.Join(",", g.Select(e => e.Node))}").ShouldBeEmpty();
        starts.Count.ShouldBe(jobs);
        report.Jobs.Count.ShouldBe(jobs);
        report.Jobs.ShouldAllBe(j => j.State == "Succeeded" && j.Attempt == 1);
    }

    /// <summary>
    /// (b) Nodes are killed with SIGKILL during executions. Every job still completes; a job runs again only if the node running it died, and
    /// only once that node has been silent for NodeTimeout; the released attempt does not count toward retries.
    /// </summary>
    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Jobs_of_killed_nodes_are_released_after_the_node_timeout(string provider)
    {
        const int jobs = 600, nodeTimeout = 8;
        await using var cluster = await Cluster.CreateAsync(provider);
        (await cluster.EnqueueAsync($"count={jobs}", "ms=1000", "parallel=16")).Errors.ShouldBe(0);
        string[] options = [$"nodetimeout={nodeTimeout}", "workers=10"];
        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => cluster.StartAsync($"b{i}", null, options)));

        var random = new Random(42);
        for (var k = 0; k < 3; k++)
        {
            await Task.Delay(3000, TestContext.Current.CancellationToken);
            var victims = cluster.Nodes.Where(n => !n.Process.HasExited).ToList();
            victims[random.Next(victims.Count)].Kill();
            await cluster.StartAsync($"b{4 + k}", null, options);
        }

        await Cluster.WaitForAsync(() => cluster.Ended() >= jobs, TimeSpan.FromSeconds(120), () => $"{cluster.Ended()}/{jobs} jobs ended\n{cluster.Diagnose()}");
        // The ledger's E precedes the outcome's record: a node killed in between leaves its job Running, to be released NodeTimeout later.
        var recorded = DateTime.UtcNow.AddSeconds(nodeTimeout + 15);
        do
        {
            await Task.Delay(2000, TestContext.Current.CancellationToken);
        }
        while (DateTime.UtcNow < recorded && (await cluster.ReportAsync()).Jobs.Any(job => job.State != "Succeeded"));

        var stats = await cluster.StopAllAsync();

        var killed = cluster.Nodes.Where(n => n.KilledAt is not null).ToDictionary(n => n.Name, n => n.KilledAt!.Value.ToUnixTimeMilliseconds());
        var report = await cluster.ReportAsync();
        var violations = new List<string>();
        var waits = new List<double>();
        var rerun = 0;
        foreach (var executions in cluster.Ledger().Where(e => e.Kind == 'S').GroupBy(e => e.JobId).Select(g => g.OrderBy(e => e.Ms).ToList()).Where(l => l.Count > 1))
        {
            rerun++;
            for (var i = 0; i < executions.Count - 1; i++)
            {
                var (earlier, later) = (executions[i], executions[i + 1]);
                if (!killed.TryGetValue(earlier.Node, out var killedAt) || later.Ms < killedAt)
                {
                    violations.Add($"{earlier.JobId} ran on {earlier.Node} then on {later.Node} without a node failure in between");
                    continue;
                }

                waits.Add((later.Ms - killedAt) / 1000.0); // release, then the wait in the queue: a released job is due now, behind the backlog
            }
        }

        // The release itself (the Released attempt's end, recorded by the node that noticed) comes NodeTimeout after the last heartbeat.
        var releases = report.Attempts.Where(a => a.Outcome == "Released" && killed.ContainsKey(a.Node))
            .Select(a => (a.JobId, Delay: (a.FinishedMs!.Value - killed[a.Node]) / 1000.0)).ToList();
        var lateOrEarly = releases.Where(r => r.Delay < nodeTimeout - 2.5 || r.Delay > nodeTimeout + 5)
            .Select(r => $"{r.JobId} released {r.Delay:F1} s after its node died (NodeTimeout {nodeTimeout} s)");
        var lost = report.Jobs.Where(j => j.State != "Succeeded").ToList();
        var countedReleases = report.Attempts.Where(a => a.Outcome == "Released" && a.CountsTowardRetries).ToList();
        Record(provider, "b.kill-9", $"jobs={jobs} killed={killed.Count} released={releases.Count} rerun={rerun} lost={lost.Count} release-delay={Range([.. releases.Select(r => r.Delay)])}s (NodeTimeout {nodeTimeout}s) kill-to-rerun={Range(waits)}s", stats);

        violations.ShouldBeEmpty();
        lateOrEarly.ShouldBeEmpty();
        lost.Select(j => $"{j.Id} is {j.State}").ShouldBeEmpty();
        report.Jobs.Count.ShouldBe(jobs);
        countedReleases.ShouldBeEmpty();
        report.Attempts.ShouldNotContain(a => a.Outcome == "Failed" || a.Outcome == "TimedOut");
        killed.Keys.Select(name => report.Nodes[name]).ShouldAllBe(status => status == "Dead");
    }

    /// <summary>(c) A recurring job every second on 3 nodes: each occurrence creates exactly one job, which runs exactly once; none is missed.</summary>
    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Each_cron_occurrence_runs_exactly_once_on_several_nodes(string provider)
    {
        await using var cluster = await Cluster.CreateAsync(provider);
        var running = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 3).Select(i => cluster.StartAsync($"c{i}", null, "recurring=1")));
        await Task.Delay(15_000, TestContext.Current.CancellationToken);
        var stats = await cluster.StopAllAsync();
        var seconds = (int)Math.Ceiling(running.Elapsed.TotalSeconds);

        var report = await cluster.ReportAsync();
        var ticks = report.Jobs.Where(j => j.Name == "chaos-tick").ToList();
        var occurrences = ticks.Select(j => DateTimeOffset.Parse(j.OccurrenceKey[(j.OccurrenceKey.IndexOf('@', StringComparison.Ordinal) + 1)..], CultureInfo.InvariantCulture)).Order().ToList();
        var gaps = occurrences.Zip(occurrences.Skip(1)).Where(p => p.Second - p.First != TimeSpan.FromSeconds(1)).Select(p => $"{p.First:HH:mm:ss}->{p.Second:HH:mm:ss}").ToList();
        var executions = cluster.Ledger().Where(e => e.Kind == 'S' && e.JobName == "chaos-tick").GroupBy(e => e.JobId).ToDictionary(g => g.Key, g => g.Count());
        var twice = executions.Where(e => e.Value > 1).ToList();
        Record(provider, "c.cron", $"occurrences={occurrences.Count} in {seconds}s distinct={occurrences.Distinct().Count()} gaps={gaps.Count} executions={executions.Values.Sum()} twice={twice.Count} nodes={string.Join(",", cluster.Ledger().Where(e => e.JobName == "chaos-tick").Select(e => e.Node).Distinct().Order())}", stats);

        // One occurrence per second while a node runs: the 15 s, plus however long the nodes took to start and stop on a loaded machine.
        occurrences.Count.ShouldBeInRange(10, seconds + 1);
        occurrences.ShouldBeUnique();
        gaps.ShouldBeEmpty();
        twice.ShouldBeEmpty();
        ticks.Where(j => j.State == "Succeeded" && !executions.ContainsKey(j.Id)).Select(j => $"{j.OccurrenceKey} succeeded without running").ShouldBeEmpty();
        ticks.Count(j => j.State == "Succeeded").ShouldBeGreaterThanOrEqualTo(occurrences.Count - 2, "every occurrence but the last ones ran");
    }

    /// <summary>(d) Under load on 4 nodes: at most 3 chaos-limited jobs at a time, and at most 1 chaos-keyed job per key at a time.</summary>
    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Concurrency_limits_hold_across_nodes(string provider)
    {
        const int each = 150;
        await using var cluster = await Cluster.CreateAsync(provider);
        var enqueued = await Task.WhenAll(
            cluster.EnqueueAsync($"count={each}", "job=limited", "ms=50", "parallel=8"),
            cluster.EnqueueAsync($"count={each}", "job=keyed", "keys=10", "ms=50", "parallel=8"));
        enqueued.ShouldAllBe(e => e.Errors == 0);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => cluster.StartAsync($"d{i}")));
        await Cluster.WaitForAsync(() => cluster.Ended() >= 2 * each, TimeSpan.FromSeconds(150), () => $"{cluster.Ended("chaos-limited")} limited, {cluster.Ended("chaos-keyed")} keyed ended\n{cluster.Logs()}");
        var stats = await cluster.StopAllAsync();

        var ledger = cluster.Ledger();
        var limited = MaxConcurrent(Intervals(ledger, "chaos-limited"));
        var perKey = Intervals(ledger, "chaos-keyed").GroupBy(i => i.Key).ToDictionary(g => g.Key, MaxConcurrent);
        Record(provider, "d.limits", $"limited max={limited} (limit 3) {Throughput(ledger, "chaos-limited")} | keyed max-per-key={perKey.Values.Max()} (limit 1) {Throughput(ledger, "chaos-keyed")}", stats);

        limited.ShouldBeInRange(1, 3);
        perKey.Where(p => p.Value != 1).Select(p => $"key {p.Key} ran {p.Value} jobs at once").ShouldBeEmpty();
        (await cluster.ReportAsync()).Jobs.ShouldAllBe(j => j.State == "Succeeded");
    }

    /// <summary>(e) 4 processes enqueue the same 50 idempotency keys at the same moment, 5 times each per process: exactly one job per key.</summary>
    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Concurrent_duplicate_enqueues_from_several_processes_create_one_job(string provider)
    {
        const int keys = 50;
        await using var cluster = await Cluster.CreateAsync(provider);
        var startAt = DateTimeOffset.UtcNow.AddSeconds(4).ToUnixTimeMilliseconds();
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            cluster.EnqueueAsync($"count={keys * 5}", $"idem=order-", $"idemkeys={keys}", "parallel=16", $"startat={startAt}")));

        var ids = results.SelectMany(r => r.Output.Split('\n'))
            .Where(l => l.StartsWith("IDEM ", StringComparison.Ordinal))
            .Select(l => l.Trim().Split(' '))
            .GroupBy(f => f[1], f => f[2])
            .ToDictionary(g => g.Key, g => g.Distinct().ToList());
        var report = await cluster.ReportAsync();
        var stored = report.Jobs.Where(j => j.IdempotencyKey != "-").ToList();
        var errors = results.SelectMany(r => r.Output.Split('\n')).Where(l => l.StartsWith("ERROR", StringComparison.Ordinal)).ToList();
        Record(provider, "e.idempotency", $"enqueues={4 * keys * 5} keys={keys} stored={stored.Count} errors={errors.Count} slowest={results.Max(r => r.Ms)}ms", []);

        errors.Distinct().ShouldBeEmpty();
        ids.Count.ShouldBe(keys);
        ids.ShouldAllBe(k => k.Value.Count == 1);
        stored.Count.ShouldBe(keys);
        stored.Select(j => j.IdempotencyKey).ShouldBeUnique();
    }

    /// <summary>
    /// (f) Network faults between the nodes and the storage (Toxiproxy, one proxy per node): latency, short cuts of every node, then one node cut
    /// off for longer than NodeTimeout. No job is lost, and a job runs twice only if it was running on the cut-off node during the partition.
    /// </summary>
    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Network_faults_neither_lose_nor_duplicate_jobs(string provider)
    {
        const int jobs = 900, nodes = 3, nodeTimeout = 8;
        await using var cluster = await Cluster.CreateAsync(provider);
        var toxiproxy = await Infrastructure.ToxiproxyAsync();
        var ports = new int[nodes];
        for (var i = 0; i < nodes; i++)
        {
            ports[i] = await toxiproxy.CreateAsync(i, cluster.Server);
        }

        (await cluster.EnqueueAsync($"count={jobs}", "ms=1000", "parallel=16")).Errors.ShouldBe(0);
        await Task.WhenAll(Enumerable.Range(0, nodes).Select(i =>
            cluster.StartAsync($"f{i}", Infrastructure.WithPort(provider, cluster.ConnectionString, ports[i]), $"nodetimeout={nodeTimeout}", "workers=10")));

        // Latency on every node.
        for (var i = 0; i < nodes; i++)
        {
            await toxiproxy.AddLatencyAsync(i, 40, 20);
        }

        await Task.Delay(5000, TestContext.Current.CancellationToken);
        for (var i = 0; i < nodes; i++)
        {
            await toxiproxy.RemoveLatencyAsync(i);
        }

        // Short cuts of every node, well under NodeTimeout: no node may be declared dead.
        for (var cut = 0; cut < 3; cut++)
        {
            await Task.WhenAll(Enumerable.Range(0, nodes).Select(i => toxiproxy.SetEnabledAsync(i, false)));
            await Task.Delay(1500, TestContext.Current.CancellationToken);
            await Task.WhenAll(Enumerable.Range(0, nodes).Select(i => toxiproxy.SetEnabledAsync(i, true)));
            await Task.Delay(2000, TestContext.Current.CancellationToken);
        }

        // Node f0 cut off for longer than NodeTimeout: the others release its jobs.
        var partitionStart = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await toxiproxy.SetEnabledAsync(0, false);
        await Task.Delay((nodeTimeout + 4) * 1000, TestContext.Current.CancellationToken);
        await toxiproxy.SetEnabledAsync(0, true);
        var partitionEnd = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await Cluster.WaitForAsync(() => cluster.Ended() >= jobs, TimeSpan.FromSeconds(150), () => $"{cluster.Ended()}/{jobs} jobs ended\n{cluster.Diagnose()}");
        await Task.Delay(3000, TestContext.Current.CancellationToken);
        var stats = await cluster.StopAllAsync();

        var report = await cluster.ReportAsync();
        var ledger = cluster.Ledger();
        var violations = new List<string>();
        var duplicates = 0;
        foreach (var executions in ledger.Where(e => e.Kind == 'S').GroupBy(e => e.JobId).Select(g => g.OrderBy(e => e.Ms).ToList()).Where(l => l.Count > 1))
        {
            duplicates++;
            for (var i = 0; i < executions.Count - 1; i++)
            {
                // At least once: only f0's death (silent for NodeTimeout from the partition) may hand one of its jobs to another node.
                var (earlier, later) = (executions[i], executions[i + 1]);
                if (earlier.Node != "f0" || later.Ms < partitionStart + ((nodeTimeout - 2.5) * 1000))
                {
                    violations.Add($"{earlier.JobId} ran on {earlier.Node} at {earlier.Ms - partitionStart} ms, then on {later.Node} at {later.Ms - partitionStart} ms (partition 0..{partitionEnd - partitionStart} ms)");
                }
            }
        }

        var lost = report.Jobs.Where(j => j.State != "Succeeded").ToList();
        var cycleErrors = cluster.Nodes.Sum(n => n.Output.Split('\n').Count(l => l.Contains("fail:", StringComparison.Ordinal)));
        Record(provider, "f.network", $"jobs={jobs} duplicates={duplicates} (allowed: f0's jobs released after the partition) violations={violations.Count} lost={lost.Count} logged-errors={cycleErrors}", stats);

        violations.Take(20).ShouldBeEmpty();
        lost.Select(j => $"{j.Id} is {j.State} on {j.Node}").ShouldBeEmpty();
        report.Jobs.Count.ShouldBe(jobs);
        report.Attempts.ShouldNotContain(a => a.Outcome == "Released" && a.CountsTowardRetries);
    }

    /// <summary>
    /// (g) SIGTERM under load. A node whose shutdown timeout (1 s) is shorter than its jobs releases them without counting an attempt, and another
    /// node runs them; a node with a long enough shutdown timeout lets its running jobs finish. Both end Stopped, not Dead.
    /// </summary>
    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Graceful_shutdown_finishes_or_releases_running_jobs(string provider)
    {
        const int jobs = 40;
        await using var cluster = await Cluster.CreateAsync(provider);
        // Both nodes wait for work before it exists, so each claims 10 jobs at once. Started one after the other with the jobs already
        // waiting, the first node would end a 6 s job and start an 11th before a second node slow to start (a loaded machine) took its 10.
        var started = await Task.WhenAll(cluster.StartAsync("g0", null, "shutdown=1", "workers=10"), cluster.StartAsync("g1", null, "shutdown=20", "workers=10"));
        var (quick, patient) = (started[0], started[1]);
        (await cluster.EnqueueAsync($"count={jobs}", "ms=6000", "parallel=8")).Errors.ShouldBe(0);
        await Cluster.WaitForAsync(
            () => cluster.Ledger().Count(e => e.Kind == 'S' && e.Node == "g0") == 10 && cluster.Ledger().Count(e => e.Kind == 'S' && e.Node == "g1") == 10,
            TimeSpan.FromSeconds(30), () => "g0 and g1 running 10 jobs each");
        quick.Terminate();
        patient.Terminate();
        var exiting = Task.WhenAll(quick.WaitForExitAsync(TimeSpan.FromSeconds(30)), patient.WaitForExitAsync(TimeSpan.FromSeconds(40)));
        await cluster.StartAsync("g2", null, "workers=20"); // after the SIGTERMs: g0 must not have finished a job first
        var exits = await exiting;
        var (quickExit, patientExit) = (exits[0], exits[1]);

        await Cluster.WaitForAsync(() => cluster.Ended() >= jobs, TimeSpan.FromSeconds(60), () => $"{cluster.Ended()}/{jobs} jobs ended\n{cluster.Diagnose()}");
        var stats = await cluster.StopAllAsync();

        var ledger = cluster.Ledger();
        var report = await cluster.ReportAsync();
        var released = ledger.Where(e => e.Node == "g0" && e.Kind == 'S').Select(e => e.JobId).ToHashSet();
        var rerunElsewhere = released.Count(id => ledger.Any(e => e.JobId == id && e.Kind == 'E' && e.Node != "g0"));
        Record(provider, "g.sigterm", $"g0(shutdown 1s) exit={quickExit.TotalSeconds:F1}s released={released.Count} rerun-elsewhere={rerunElsewhere} | g1(shutdown 20s) exit={patientExit.TotalSeconds:F1}s finished={ledger.Count(e => e.Node == "g1" && e.Kind == 'E')}", stats);

        quickExit.ShouldBeLessThan(TimeSpan.FromSeconds(8), "g0 (shutdown timeout 1 s) stops quickly");
        ledger.ShouldNotContain(e => e.Node == "g0" && e.Kind == 'E');
        rerunElsewhere.ShouldBe(released.Count);
        ledger.Count(e => e.Node == "g1" && e.Kind == 'E').ShouldBe(10);
        ledger.ShouldNotContain(e => e.Node == "g1" && e.Kind == 'C');
        report.Jobs.ShouldAllBe(j => j.State == "Succeeded");
        var g0Attempts = report.Attempts.Where(a => a.Node == "g0").ToList();
        g0Attempts.Count.ShouldBe(10);
        g0Attempts.ShouldAllBe(a => a.Outcome == "Released" && !a.CountsTowardRetries);
        report.Nodes["g0"].ShouldBe("Stopped");
        report.Nodes["g1"].ShouldBe("Stopped");
    }

    private static IEnumerable<(string Key, long Start, long End)> Intervals(IReadOnlyList<LedgerEvent> ledger, string jobName)
    {
        var ends = ledger.Where(e => e.Kind != 'S' && e.JobName == jobName).ToDictionary(e => (e.JobId, e.Attempt, e.Node), e => e.Ms);
        return ledger.Where(e => e.Kind == 'S' && e.JobName == jobName).Select(e => (e.Key, e.Ms, ends.GetValueOrDefault((e.JobId, e.Attempt, e.Node), long.MaxValue)));
    }

    /// <summary>The most intervals open at once; an interval ending at the very millisecond another starts does not overlap it.</summary>
    private static int MaxConcurrent(IEnumerable<(string Key, long Start, long End)> intervals)
    {
        var max = 0;
        var open = 0;
        foreach (var (_, delta) in intervals.SelectMany(i => new[] { (i.Start, 1), (i.End, -1) }).OrderBy(p => p.Item1).ThenBy(p => p.Item2))
        {
            open += delta;
            max = Math.Max(max, open);
        }

        return max;
    }

    private static string Throughput(IReadOnlyList<LedgerEvent> ledger, string jobName)
    {
        var events = ledger.Where(e => e.JobName == jobName).ToList();
        var span = (events.Max(e => e.Ms) - events.Min(e => e.Ms)) / 1000.0;
        return string.Create(CultureInfo.InvariantCulture, $"{events.Count(e => e.Kind == 'E') / span:F0}/s over {span:F1}s");
    }

    private static string Range(List<double> values)
        => values.Count == 0 ? "-" : string.Create(CultureInfo.InvariantCulture, $"{values.Min():F1}..{values.Max():F1}");

    private static void Record(string provider, string test, string result, IReadOnlyList<string> stats)
    {
        var text = $"{DateTimeOffset.Now:HH:mm:ss} [{provider}] {test}: {result}\n{string.Concat(stats.Select(s => $"    {s}\n"))}";
        TestContext.Current.TestOutputHelper?.WriteLine(text);
        File.AppendAllText(ResultsFile, text);
    }
}
