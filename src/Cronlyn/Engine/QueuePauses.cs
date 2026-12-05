using System.Globalization;
using System.Text.Json.Nodes;
using Cronlyn.Storage;

namespace Cronlyn.Engine;

/// <summary>
/// Which queues are paused, shared by all nodes: one stored value per queue (scope <c>cronlyn.queues</c>), so pausing one queue never races
/// with pausing another. A node leaves paused queues out of its claims.
/// </summary>
internal static class QueuePauses
{
    private const string Scope = "cronlyn.queues";

    /// <summary>The queues a node claims from, in priority order: <see cref="CronlynBuilder.Queues"/>, then the queues of the registered jobs, then <c>default</c>.</summary>
    public static string[] Known(CronlynBuilder options, JobRegistry registry) => [.. options.Queues
        .Concat(registry.All.Select(j => j.Options.Queue ?? "default"))
        .Append("default")
        .Distinct(StringComparer.Ordinal)];

    public static async Task<bool> IsPausedAsync(IJobStorage storage, string queue, CancellationToken cancellationToken = default)
        => (await GetAsync(storage, queue, cancellationToken)).IsPaused;

    /// <summary>The queue's pause state, with the reason, author and time of the pause while paused.</summary>
    public static async Task<QueueStatus> GetAsync(IJobStorage storage, string queue, CancellationToken cancellationToken = default)
    {
        // The value is "False" once resumed, or the pause as a JSON object (a bare "True" from earlier versions is a pause without details).
        var value = await storage.GetValueAsync(Scope, queue, cancellationToken);
        if (value is null || value == bool.FalseString)
        {
            return new QueueStatus(queue, IsPaused: false);
        }

        if (value.Length == 0 || value[0] != '{' || JsonNode.Parse(value) is not JsonObject pause)
        {
            return new QueueStatus(queue, IsPaused: true);
        }

        return new QueueStatus(
            queue,
            IsPaused: true,
            (string?)pause["reason"],
            (string?)pause["by"],
            pause["at"] is { } at ? DateTimeOffset.Parse((string)at!, CultureInfo.InvariantCulture) : null);
    }

    /// <summary>Pauses the queue, storing who paused it, when and why.</summary>
    public static Task PauseAsync(IJobStorage storage, string queue, string? reason, string by, DateTimeOffset at, CancellationToken cancellationToken = default)
        => storage.SetValueAsync(
            Scope,
            queue,
            new JsonObject { ["reason"] = reason, ["by"] = by, ["at"] = at.ToString("O", CultureInfo.InvariantCulture) }.ToJsonString(),
            null,
            cancellationToken);

    /// <summary>Resumes the queue: the pause and its reason are gone.</summary>
    public static Task ResumeAsync(IJobStorage storage, string queue, CancellationToken cancellationToken = default)
        => storage.SetValueAsync(Scope, queue, bool.FalseString, null, cancellationToken);

    /// <summary>The queues of <paramref name="queues"/> that are not paused, in the same order.</summary>
    public static async Task<IReadOnlyList<string>> ActiveAsync(IJobStorage storage, IReadOnlyList<string> queues, CancellationToken cancellationToken = default)
    {
        var active = new List<string>(queues.Count);
        foreach (var queue in queues)
        {
            if (!await IsPausedAsync(storage, queue, cancellationToken))
            {
                active.Add(queue);
            }
        }

        return active;
    }
}
