using System.Reflection;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>docs/storage-and-clustering.md "Multi-node": a started node is listed at once, not only after its loop's first cycle.</summary>
public class NodeStartTests
{
    [Fact]
    public async Task A_node_registers_itself_before_its_start_returns()
    {
        var storage = new InMemoryJobStorage();
        var recording = DispatchProxy.Create<IJobStorage, HeartbeatRecorder>();
        ((HeartbeatRecorder)(object)recording).Inner = storage;
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddPingJob(), services => services.AddSingleton(recording), start: false);

        // The node's loop runs with the execution context suppressed: only a heartbeat written by StartAsync itself sees this flag.
        HeartbeatRecorder.DuringStart.Value = true;
        await host.StartNodeAsync();
        HeartbeatRecorder.DuringStart.Value = false;

        HeartbeatRecorder.HeartbeatsDuringStart.ShouldBe(1);
        (await host.Storage.GetNodesAsync()).Single().Status.ShouldBe(NodeStatus.Active);
    }

    public class HeartbeatRecorder : DispatchProxy
    {
        public static readonly AsyncLocal<bool> DuringStart = new();

        public static int HeartbeatsDuringStart { get; private set; }

        internal IJobStorage Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IJobStorage.HeartbeatAsync) && DuringStart.Value)
            {
                HeartbeatsDuringStart++;
            }

            return targetMethod.Invoke(Inner, args);
        }
    }
}
