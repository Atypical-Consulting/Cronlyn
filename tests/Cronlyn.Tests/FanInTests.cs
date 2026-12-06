using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>docs/workflows.md "Fan-out and fan-in (v2)": when the merge job runs, with what, and when the fan-out fails instead.</summary>
public class FanInTests
{
    [Fact]
    public async Task The_merge_job_gets_the_branch_results_in_branch_order()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFanOut().AddVersionedJob().AddMergeTrailsJob(), start: false);
        var id = await FanOuts(host).FanOut<Versioned>([new Trail(["a"]), new Trail(["b"])]).FanIn<MergeTrails>().EnqueueAsync();

        var status = await RunAsync(host, id);

        (status.State, status.FailedBranches.Count).ShouldBe((FanOutState.Succeeded, 0));
        (await host.Storage.GetJobAsync(status.MergeJobId!.Value))!.Payload.ShouldBe("""[{"path":["a"]},{"path":["b"]}]""");
    }

    [Theory]
    [InlineData(FanInPolicy.AllMustSucceed, FanOutState.Failed, null)]
    [InlineData(FanInPolicy.AllComplete, FanOutState.Succeeded, "[null,null]")]
    public async Task A_dead_lettered_branch_fails_the_fan_out_or_gives_null_by_policy(FanInPolicy policy, FanOutState state, string? merged)
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFanOut().AddFlakyJob().AddMergeTrailsJob(), start: false);
        var id = await FanOuts(host).FanOut<Flaky>([new Ticket("ok", level: 0), new Ticket("bad", level: 99)]).FanIn<MergeTrails>(policy).EnqueueAsync();
        var bad = (await FanOuts(host).GetAsync(id))!.Branches[1];

        var status = await RunAsync(host, id);

        (status.State, status.FailedBranches.Single()).ShouldBe((state, bad));
        (status.MergeJobId is null ? null : (await host.Storage.GetJobAsync(status.MergeJobId.Value))!.Payload).ShouldBe(merged);
    }

    [Fact]
    public async Task A_branch_cancelled_before_it_runs_still_settles_the_fan_out()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFanOut().AddFlakyJob().AddMergeTrailsJob(), start: false);
        var id = await FanOuts(host).FanOut<Flaky>([new Ticket("ok", level: 0), new Ticket("later", level: 0)]).FanIn<MergeTrails>(FanInPolicy.AllComplete).EnqueueAsync();
        var cancelled = (await FanOuts(host).GetAsync(id))!.Branches[1];
        await host.Jobs.CancelAsync(cancelled);

        var status = await RunAsync(host, id);

        (status.State, status.FailedBranches.Single()).ShouldBe((FanOutState.Succeeded, cancelled));
    }

    [Fact]
    public async Task A_fan_out_without_its_fan_in_support_is_refused()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob().AddMergeTrailsJob(), start: false);
        var fanOuts = new FanOutScheduler(host.Jobs, host.Storage, host.Clock);

        await Should.ThrowAsync<InvalidOperationException>(() => fanOuts.FanOut<Flaky>([new Ticket("a")]).FanIn<MergeTrails>().EnqueueAsync());
    }

    [Fact]
    public async Task A_fan_out_is_cancelled_once_and_jobs_outside_it_still_run()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFanOut().AddFlakyJob().AddMergeTrailsJob(), start: false);
        var id = await FanOuts(host).FanOut<Flaky>([new Ticket("a", level: 0)]).FanIn<MergeTrails>().EnqueueAsync();
        var plain = await host.Jobs.EnqueueAsync<Flaky>(new Ticket("plain", level: 0));

        (await FanOuts(host).CancelAsync(id), await FanOuts(host).CancelAsync(id)).ShouldBe((true, false));
        var status = await RunAsync(host, id);

        (status.State, (await host.Storage.GetJobAsync(plain))!.State).ShouldBe((FanOutState.Cancelled, JobState.Succeeded));
    }

    private static FanOutScheduler FanOuts(TestHost host) => host.Host.Services.GetRequiredService<FanOutScheduler>();

    private static async Task<FanOutStatus> RunAsync(TestHost host, Guid id)
    {
        await host.StartNodeAsync();
        await host.RunUntilDoneAsync();
        return (await FanOuts(host).GetAsync(id)).ShouldNotBeNull();
    }
}

/// <summary>The merge job of these fan-outs: it takes the branch results, a null for each branch that did not succeed.</summary>
[CronlynJob("merge-trails")]
public sealed class MergeTrails : IJob<Trail?[]>
{
    public Task ExecuteAsync(Trail?[] payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
