using System.Globalization;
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
        => await storage.GetValueAsync(Scope, queue, cancellationToken) is { } value && bool.Parse(value);

    public static Task SetAsync(IJobStorage storage, string queue, bool paused, CancellationToken cancellationToken = default)
        => storage.SetValueAsync(Scope, queue, paused.ToString(CultureInfo.InvariantCulture), null, cancellationToken);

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
