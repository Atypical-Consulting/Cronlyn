using System.Reflection;
using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>docs/workflows.md "Fan-out and fan-in (v2)": cancelling a fan-out never lets a waiting branch start.</summary>
public class FanOutCancelTests
{
    [Fact]
    public async Task Cancelling_a_fan_out_cancels_its_waiting_branches_before_its_running_ones()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFanOut().AddPingJob().AddFlakyJob(), start: false);
        await using var scope = host.Host.Services.CreateAsyncScope();
        var fanOuts = scope.ServiceProvider.GetRequiredService<FanOutScheduler>();
        var id = await fanOuts.FanOut<Ping>([new Ticket("A"), new Ticket("B"), new Ticket("C")]).FanIn<Flaky>().EnqueueAsync();
        var branches = (await fanOuts.GetAsync(id)).ShouldNotBeNull().Branches;

        // The first branch reads as running: stopping it would free a worker, so the two waiting ones must be cancelled before it.
        var recorder = DispatchProxy.Create<IJobScheduler, CancelRecorder>();
        var calls = (CancelRecorder)(object)recorder;
        calls.Inner = host.Jobs;
        calls.Running = branches[0];

        (await new FanOutScheduler(recorder, host.Storage, host.Clock).CancelAsync(id)).ShouldBeTrue();

        calls.Cancelled.ShouldBe([branches[1], branches[2], branches[0]]);
    }

    public class CancelRecorder : DispatchProxy
    {
        public IJobScheduler Inner { get; set; } = null!;

        public JobId Running { get; set; }

        public List<JobId> Cancelled { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IJobScheduler.CancelAsync) && args![0] is JobId cancelled)
            {
                Cancelled.Add(cancelled);
            }

            var result = targetMethod.Invoke(Inner, args);
            return targetMethod.Name == nameof(IJobScheduler.GetJobAsync) && args![0] is JobId read && read == Running
                ? AsRunning((Task<JobExecution?>)result!)
                : result;
        }

        private static async Task<JobExecution?> AsRunning(Task<JobExecution?> job) => (await job)! with { State = JobState.Running };
    }
}
