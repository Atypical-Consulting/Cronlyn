namespace Cronlyn;

/// <summary>
/// The scheduler node of this process: the one <c>AddCronlyn</c> runs in the host. It is not registered by <c>AddCronlynClient</c>, which has no node.
/// </summary>
public interface ICronlynNode
{
    /// <summary>The node's id, the <see cref="NodeOptions.Name"/> it writes to storage; available as soon as the container is built.</summary>
    string NodeId { get; }

    /// <summary>True from the end of the host's start until this node begins to stop; false before the start and during and after the stop.</summary>
    bool IsRunning { get; }

    /// <summary>
    /// Stops this node alone, as the host's shutdown would: it claims no more jobs, running jobs follow the graceful shutdown rules,
    /// and a node that was running is recorded <c>Stopped</c>. Idempotent and safe next to the host's own shutdown; a stopped node stays stopped until the process restarts.
    /// </summary>
    /// <param name="cancellationToken">Bounds the wait for running jobs, like the host's shutdown token.</param>
    Task StopAsync(CancellationToken cancellationToken = default);
}
