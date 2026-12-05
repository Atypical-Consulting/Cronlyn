using Cronlyn.Storage;

namespace Cronlyn.Dashboard;

/// <summary>
/// The dead letters that share an error: <paramref name="Error"/> is a Cronlyn code (<c>CRN-LLM-INVALID-OUTPUT</c>), else the short exception
/// type of the last attempt (<c>HttpRequestException</c>, the full name in <paramref name="ExceptionType"/>), else <c>Unknown</c>.
/// </summary>
/// <param name="Error">What the group's jobs failed with.</param>
/// <param name="ExceptionType">The full exception type when <paramref name="Error"/> is its short form; null otherwise.</param>
/// <param name="Why">The last attempt's message of the group's newest dead letter, secrets redacted.</param>
/// <param name="Count">How many dead letters the group holds; null when <c>Authorize</c> rules may hide jobs (a count would reveal them).</param>
/// <param name="Jobs">The job names in the group, most dead letters first.</param>
/// <param name="Since">When the group's oldest dead letter finished.</param>
internal sealed record DeadLetterGroup(string Error, string? ExceptionType, string? Why, long? Count, IReadOnlyList<string> Jobs, DateTimeOffset? Since);

/// <summary>Groups the dead letters that match a filter by the error of each job's newest dead letter (the Dead letters page, By error).</summary>
internal static class DeadLetterGroups
{
    public const string Unknown = "Unknown";

    /// <summary>
    /// For each registered job name (or only the filter's), the dead letters that match <paramref name="filter"/>, grouped by the error of
    /// that job's newest one: a job whose dead letters carry two errors sits under its newest. A job whose newest dead letter
    /// <paramref name="canSee"/> refuses is left out, and dead letters of a name this app does not register are not grouped.
    /// </summary>
    public static async Task<IReadOnlyList<DeadLetterGroup>> ReadAsync(
        IJobStorage storage, JobRegistry registry, SecretRedactor redactor, JobQuery filter, Func<JobExecution, bool> canSee, bool withCounts,
        CancellationToken cancellationToken = default)
    {
        var names = registry.All.Select(j => j.Name);
        if (filter.JobName is { } name)
        {
            names = [name];
        }

        var jobs = new List<(string Name, string Error, string? Type, string? Why, long Count, DateTimeOffset Newest, DateTimeOffset Oldest)>();

        // ponytail: one count and three reads per registered job on each poll; a core error filter (JobFilter.ErrorCode) if that load matters.
        foreach (var each in names.Distinct(StringComparer.Ordinal))
        {
            var query = filter with { JobName = each, States = [JobState.DeadLettered], Cursor = null, Limit = 1 };
            var count = await storage.CountJobsAsync(query, cancellationToken);
            if (count == 0
                || (await storage.QueryJobsAsync(query, cancellationToken)).Items is not [var newest, ..]
                || !canSee(newest))
            {
                continue;
            }

            var oldest = (await storage.QueryJobsAsync(query with { OldestFirst = true }, cancellationToken)).Items is [var first, ..] ? first : newest;
            var last = (await storage.GetAttemptsAsync(newest.Id, cancellationToken)).MaxBy(a => a.Number);
            var (error, type) = newest.ErrorCode is { } code ? (code, null)
                : last?.ExceptionType is { } full ? (full.Split('.')[^1], full)
                : (Unknown, null);
            var why = last?.ExceptionMessage is { } message ? redactor.Redact(message) : null;
            jobs.Add((each, error, type, why, count, newest.FinishedAt ?? newest.CreatedAt, oldest.FinishedAt ?? oldest.CreatedAt));
        }

        return [.. jobs
            .GroupBy(j => j.Error, StringComparer.Ordinal)
            .Select(g =>
            {
                var newest = g.MaxBy(j => j.Newest);
                var ordered = withCounts ? g.OrderByDescending(j => j.Count).ThenBy(j => j.Name, StringComparer.Ordinal) : g.OrderBy(j => j.Name, StringComparer.Ordinal);
                return new DeadLetterGroup(g.Key, newest.Type, newest.Why, withCounts ? g.Sum(j => j.Count) : null, [.. ordered.Select(j => j.Name)], g.Min(j => j.Oldest));
            })
            .OrderByDescending(g => g.Count ?? 0)
            .ThenBy(g => g.Error, StringComparer.Ordinal)];
    }
}
