using Microsoft.Extensions.Hosting;

namespace Cronlyn.Engine;

/// <summary>
/// The node: seeds recurring jobs, heartbeats, creates occurrences, claims and runs jobs, releases dead nodes' jobs, cleans up.
/// Not registered in client mode. Skeleton: the engine work package implements it.
/// </summary>
internal sealed class CronlynHostedService : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
