using Cronlyn.Storage;

namespace Cronlyn.Dashboard.Internal.Scene;

/// <summary>The dead letters of one error code: one pallet of the factory floor.</summary>
/// <param name="Code">The <see cref="JobExecution.ErrorCode"/>, else the short type name of the last attempt's exception, else <c>Unknown</c>; <c>Other</c> for the merged group.</param>
/// <param name="Count">How many dead letters of the grouped share carry it.</param>
/// <param name="Jobs">Each job with dead letters under this code, most first.</param>
/// <param name="Ids">The grouped executions, for Retry.</param>
/// <param name="Codes">The codes it holds: one, or every code merged into <c>Other</c>.</param>
internal sealed record PalletGroup(string Code, long Count, IReadOnlyList<(string Job, long Count)> Jobs, IReadOnlyList<JobId> Ids, IReadOnlyList<string> Codes)
{
    /// <summary>How many codes this group merges; 0 for a group of one code, even one whose code is <c>Other</c>.</summary>
    public int OtherCodes => Codes.Count > 1 ? Codes.Count : 0;
}

/// <summary>The newest dead letters the user may see, grouped by error code, most first.</summary>
/// <param name="Groups">Every code, most first (ties by code).</param>
/// <param name="Jobs">Every job with a grouped dead letter, most first.</param>
/// <param name="ByQueue">The grouped dead letters per queue.</param>
/// <param name="Grouped">How many dead letters were read (at most <see cref="PalletGroups.Max"/>).</param>
/// <param name="Visible">How many of them the user may see.</param>
/// <param name="Total">Every dead letter in storage.</param>
/// <param name="Newest">The newest dead letter read, or null for none: with <paramref name="Total"/>, what tells a stale grouping.</param>
internal sealed record PalletGrouping(
    IReadOnlyList<PalletGroup> Groups, IReadOnlyList<(string Job, long Count)> Jobs, IReadOnlyDictionary<string, long> ByQueue, long Grouped, long Visible, long Total, JobId? Newest)
{
    public static readonly PalletGrouping Empty = new([], [], new Dictionary<string, long>(StringComparer.Ordinal), 0, 0, 0, null);

    /// <summary>The pallets to draw: every group up to <paramref name="max"/>, else the first <paramref name="max"/> − 1 and one <c>Other</c>.</summary>
    public IReadOnlyList<PalletGroup> Pallets(int max)
    {
        if (Groups.Count <= max)
        {
            return Groups;
        }

        var rest = Groups.Skip(max - 1).ToList();
        var jobs = Merge(rest.SelectMany(g => g.Jobs));
        var other = new PalletGroup(PalletGroups.Other, rest.Sum(g => g.Count), jobs, [.. rest.SelectMany(g => g.Ids)], [.. rest.Select(g => g.Code)]);
        return [.. Groups.Take(max - 1), other];
    }

    internal static IReadOnlyList<(string Job, long Count)> Merge(IEnumerable<(string Job, long Count)> jobs)
        => [.. jobs.GroupBy(j => j.Job, StringComparer.Ordinal).Select(g => (g.Key, g.Sum(j => j.Count))).OrderByDescending(j => j.Item2).ThenBy(j => j.Key, StringComparer.Ordinal)];
}

/// <summary>
/// Groups dead letters by error code for the factory floor's pallets. Nothing in the core groups them, so the dashboard reads the newest
/// <see cref="Max"/> and groups those. ponytail: the cap and the attempt read per execution without an error code are the ceiling; a core
/// grouping read lifts both.
/// </summary>
internal static class PalletGroups
{
    /// <summary>How many of the newest dead letters are grouped.</summary>
    public const int Max = 1000;

    /// <summary>The merged group past the drawn pallets.</summary>
    public const string Other = "Other";

    /// <summary>
    /// Reads and groups the newest <see cref="Max"/> dead letters <paramref name="canSee"/> lets through. <paramref name="keys"/> keeps each
    /// execution's code between reads, so an attempt is read once per execution without an <see cref="JobExecution.ErrorCode"/>.
    /// </summary>
    public static async Task<PalletGrouping> ReadAsync(IJobStorage storage, Func<JobExecution, bool> canSee, Dictionary<JobId, string> keys, long total)
    {
        var read = new List<JobExecution>();
        string? cursor = null;
        do
        {
            var page = await storage.QueryJobsAsync(new JobQuery { States = [JobState.DeadLettered], Limit = 500, Cursor = cursor });
            read.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null && read.Count < Max);

        if (read.Count > Max)
        {
            read.RemoveRange(Max, read.Count - Max);
        }

        var visible = read.Where(canSee).ToList();
        var coded = new List<(JobExecution Job, string Code)>(visible.Count);
        foreach (var job in visible)
        {
            if (!keys.TryGetValue(job.Id, out var code))
            {
                code = job.ErrorCode;
                if (code is null)
                {
                    var attempts = await storage.GetAttemptsAsync(job.Id);
                    code = (attempts.Count > 0 ? ShortName(attempts[^1].ExceptionType) : null) ?? "Unknown";
                }

                keys[job.Id] = code;
            }

            coded.Add((job, code));
        }

        // Only the executions of this read stay cached: the circuit's cache never grows past Max.
        var current = read.Select(j => j.Id).ToHashSet();
        foreach (var stale in keys.Keys.Where(id => !current.Contains(id)).ToList())
        {
            keys.Remove(stale);
        }

        var groups = coded
            .GroupBy(c => c.Code, StringComparer.Ordinal)
            .Select(g => new PalletGroup(
                g.Key,
                g.Count(),
                PalletGrouping.Merge(g.Select(c => (c.Job.JobName, 1L))),
                [.. g.Select(c => c.Job.Id)],
                [g.Key]))
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Code, StringComparer.Ordinal)
            .ToList();
        var byQueue = visible.GroupBy(j => j.Queue, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.Ordinal);
        return new PalletGrouping(groups, PalletGrouping.Merge(visible.Select(j => (j.JobName, 1L))), byQueue, read.Count, visible.Count, total, read.Count > 0 ? read[0].Id : null);
    }

    /// <summary><c>System.TimeoutException</c> becomes <c>TimeoutException</c>.</summary>
    internal static string? ShortName(string? type) => type?[(type.AsSpan().LastIndexOf('.') + 1)..];
}
