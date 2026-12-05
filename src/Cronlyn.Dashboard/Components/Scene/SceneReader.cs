using Cronlyn.Storage;

namespace Cronlyn.Dashboard.Internal.Scene;

/// <summary>How much of the floor a scene draws: the overview's panel or the Factory floor page.</summary>
internal sealed record SceneLimits(int Belts, int Machines, int Pallets)
{
    public static readonly SceneLimits Overview = new(5, 4, 3);

    public static readonly SceneLimits Floor = new(12, 12, 9);
}

/// <summary>
/// What the browser reports when the scene mounts: whether it draws with WebGL, whether it asks for reduced motion, and whether the scene is
/// hidden (the overview's, on a phone).
/// </summary>
internal sealed record SceneSupport(bool Webgl, bool ReducedMotion, bool Hidden = false);

/// <summary>A belt (a queue) as the module draws it; <see cref="Waiting"/> is null while Authorize rules may hide jobs.</summary>
internal sealed record SceneBelt(string Key, bool Paused, long? Waiting);

/// <summary>A machine (a worker), the belts it takes jobs from, and what it runs; <see cref="Running"/> is null while rules may hide jobs.</summary>
internal sealed record SceneMachine(string Key, bool Lost, long? Running, IReadOnlyList<string> Belts);

/// <summary>A pallet (an error code) and its dead letters.</summary>
internal sealed record ScenePallet(string Key, long Count);

/// <summary>A crate that moves: from a belt to the shipping belt (<c>ship</c>) or to a pallet (<c>pallet:N</c>).</summary>
internal sealed record SceneArrival(string Belt, string To);

/// <summary>The module's only input besides the DOM labels: serialized camelCase and passed to <c>update(host, frame)</c>.</summary>
internal sealed record SceneFrame(
    bool Floor, bool Still, IReadOnlyList<SceneBelt> Belts, IReadOnlyList<SceneMachine> Machines, IReadOnlyList<ScenePallet> Pallets,
    int MoreQueues, int MoreWorkers, IReadOnlyList<SceneArrival> Arrivals);

/// <summary>A drawn belt's finished executions, compared from one read to the next to move crates.</summary>
internal sealed record SceneBeltCount(string Queue, long Succeeded, long DeadLettered);

/// <summary>One read of the storage for the scene.</summary>
internal sealed record SceneSnapshot
{
    /// <summary>The queues the user may see, highest priority first.</summary>
    public required IReadOnlyList<QueueStatus> Queues { get; init; }

    /// <summary>The live workers, then the ones lost in the last 24 hours.</summary>
    public required IReadOnlyList<NodeInfo> Nodes { get; init; }

    /// <summary>The waiting jobs per queue; null while rules may hide jobs.</summary>
    public IReadOnlyDictionary<string, long>? Waiting { get; init; }

    /// <summary>The running jobs per drawn worker; null while rules may hide jobs.</summary>
    public IReadOnlyDictionary<string, long>? Running { get; init; }

    /// <summary>Every running job; null while rules may hide jobs.</summary>
    public long? RunningTotal { get; init; }

    /// <summary>Every succeeded execution; null while rules may hide jobs.</summary>
    public long? Succeeded { get; init; }

    /// <summary>The drawn belts' finished executions.</summary>
    public required IReadOnlyList<SceneBeltCount> Belts { get; init; }

    /// <summary>The newest dead letters, grouped by code.</summary>
    public required PalletGrouping Grouping { get; init; }

    /// <summary>The dead letters the user may see: every one, or the visible share of the grouped ones while rules may hide jobs.</summary>
    public required long DeadLettered { get; init; }
}

/// <summary>Reads the storage for the scene once per poll, and turns two reads into the crates that move.</summary>
internal static class SceneReader
{
    /// <summary>At most this many crates leave one belt per poll: the mock's one crate per belt every 650 ms fits two in a second.</summary>
    public const int CratesPerBelt = 2;

    /// <summary>
    /// Reads queues, backlog, workers, counts per drawn belt and machine, and totals. The dead letters are grouped again only when their
    /// total or the newest of them changed since <paramref name="previous"/> (one retried and another dead-lettered leave the total as it was). ponytail: about 40 reads per second per open floor page; move the per-belt counts to
    /// the per-minute counters or a grouped count if that load shows.
    /// </summary>
    public static async Task<SceneSnapshot> ReadAsync(
        IJobScheduler scheduler, IJobStorage storage, SceneLimits limits, bool hasRules, Func<string, bool> canSeeQueue, Func<JobExecution, bool> canSee,
        DateTimeOffset now, SceneSnapshot? previous, Dictionary<JobId, string> keys)
    {
        var queues = (await scheduler.GetQueuesAsync()).Where(q => canSeeQueue(q.Name)).ToList();
        var nodes = (await scheduler.GetNodesAsync())
            .Where(n => n.Status == NodeStatus.Active || (n.Status == NodeStatus.Dead && now - n.LastHeartbeatAt <= TimeSpan.FromHours(24)))
            .OrderBy(n => n.Status == NodeStatus.Dead)
            .ThenBy(n => n.NodeId, StringComparer.Ordinal)
            .ToList();

        var total = await storage.CountJobsAsync(new JobQuery { States = [JobState.DeadLettered] });
        var newest = total == 0 ? null : (await storage.QueryJobsAsync(new JobQuery { States = [JobState.DeadLettered], Limit = 1 })).Items is [var first, ..] ? first.Id : (JobId?)null;
        var grouping = previous is not null && previous.Grouping.Total == total && previous.Grouping.Newest == newest
            ? previous.Grouping
            : total == 0 ? PalletGrouping.Empty : await PalletGroups.ReadAsync(storage, canSee, keys, total);

        var belts = new List<SceneBeltCount>();
        foreach (var queue in queues.Take(limits.Belts))
        {
            // With rules, the succeeded counts are left out and the dead letters come from the visible grouped share.
            belts.Add(hasRules
                ? new SceneBeltCount(queue.Name, 0, grouping.ByQueue.GetValueOrDefault(queue.Name))
                : new SceneBeltCount(
                    queue.Name,
                    await storage.CountJobsAsync(new JobQuery { Queue = queue.Name, States = [JobState.Succeeded] }),
                    await storage.CountJobsAsync(new JobQuery { Queue = queue.Name, States = [JobState.DeadLettered] })));
        }

        if (hasRules)
        {
            return new SceneSnapshot { Queues = queues, Nodes = nodes, Belts = belts, Grouping = grouping, DeadLettered = grouping.Visible };
        }

        var running = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var node in nodes.Take(limits.Machines).Where(n => n.Status == NodeStatus.Active))
        {
            running[node.NodeId] = await storage.CountJobsAsync(new JobQuery { NodeId = node.NodeId, States = [JobState.Running] });
        }

        return new SceneSnapshot
        {
            Queues = queues,
            Nodes = nodes,
            Waiting = (await storage.GetBacklogAsync()).GroupBy(b => b.Queue, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Sum(b => b.Count), StringComparer.Ordinal),
            Running = running,
            RunningTotal = await storage.CountJobsAsync(new JobQuery { States = [JobState.Running] }),
            Succeeded = await storage.CountJobsAsync(new JobQuery { States = [JobState.Succeeded] }),
            Belts = belts,
            Grouping = grouping,
            DeadLettered = total,
        };
    }

    /// <summary>
    /// The crates that move between two reads: per belt, one per rise of its dead letters (at most <see cref="CratesPerBelt"/>), each to a
    /// pallet whose count rose (largest rise first, never more than its rise), then one per rise of its successes in the slots left. A fall
    /// moves nothing, nothing is carried to the next poll, and the first read moves nothing.
    /// </summary>
    public static IReadOnlyList<SceneArrival> Arrivals(SceneSnapshot? previous, SceneSnapshot current, IReadOnlyList<PalletGroup> pallets)
    {
        if (previous is null)
        {
            return [];
        }

        var before = previous.Belts.ToDictionary(b => b.Queue, StringComparer.Ordinal);
        var was = previous.Grouping.Groups.ToDictionary(g => g.Code, g => g.Count, StringComparer.Ordinal);
        var now = current.Grouping.Groups.ToDictionary(g => g.Code, g => g.Count, StringComparer.Ordinal);
        var rises = pallets.Select(p => p.Codes.Sum(c => Math.Max(0, now.GetValueOrDefault(c) - was.GetValueOrDefault(c)))).ToArray();

        var arrivals = new List<SceneArrival>();
        for (var i = 0; i < current.Belts.Count; i++)
        {
            var belt = current.Belts[i];
            if (!before.TryGetValue(belt.Queue, out var last))
            {
                continue;
            }

            var sent = 0;
            for (var dead = Math.Min(Math.Max(0, belt.DeadLettered - last.DeadLettered), CratesPerBelt); dead > 0; dead--)
            {
                var target = Array.IndexOf(rises, rises.DefaultIfEmpty(0).Max());
                if (target < 0 || rises[target] == 0)
                {
                    break;
                }

                rises[target]--;
                arrivals.Add(new SceneArrival($"queue:{i}", $"pallet:{target}"));
                sent++;
            }

            for (var ok = Math.Min(Math.Max(0, belt.Succeeded - last.Succeeded), CratesPerBelt - sent); ok > 0; ok--)
            {
                arrivals.Add(new SceneArrival($"queue:{i}", "ship"));
            }
        }

        return arrivals;
    }
}
