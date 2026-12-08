using Cronlyn.Storage;
using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>docs/workflows.md "Branch keys and tags": validation of branch options and how a job's fan-outs are found.</summary>
public class FanOutBranchOptionsTests
{
    [Fact]
    public async Task A_refused_selector_stores_no_branch()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFanOut().AddPingJob().AddFlakyJob(), start: false);
        await using var scope = host.Host.Services.CreateAsyncScope();
        var fanOuts = scope.ServiceProvider.GetRequiredService<FanOutScheduler>();
        var tickets = new object[] { new Ticket("A"), new Ticket("B") };

        var reserved = await Should.ThrowAsync<CronlynException>(() => fanOuts
            .FanOut<Ping>(tickets, (_, i) => new FanOutBranchOptions { IdempotencyKey = i == 1 ? "cronlyn-x" : "a" }).FanIn<Flaky>().EnqueueAsync());
        reserved.Code.ShouldBe(CronlynErrorCodes.InvalidRequest);
        reserved.Message.ShouldBe("branches[1]: idempotency keys starting with cronlyn- are reserved");

        var duplicate = await Should.ThrowAsync<CronlynException>(() => fanOuts
            .FanOut<Ping>(tickets, (_, _) => new FanOutBranchOptions { IdempotencyKey = "same" }).FanIn<Flaky>().EnqueueAsync());
        duplicate.Message.ShouldBe("branches[1]: the idempotency key same is already used by branches[0]");

        var badTag = await Should.ThrowAsync<CronlynException>(() => fanOuts
            .FanOut<Ping>(tickets, (_, i) => new FanOutBranchOptions { Tags = i == 0 ? new Dictionary<string, string> { ["cronlyn.x"] = "1" } : null }).FanIn<Flaky>().EnqueueAsync());
        badTag.Code.ShouldBe(CronlynErrorCodes.InvalidRequest);
        badTag.Message.ShouldStartWith("branches[0]: ");

        (await host.Storage.CountJobsAsync(new JobQuery())).ShouldBe(0);
    }

    [Fact]
    public async Task A_branch_is_found_by_its_tag_a_reused_job_by_its_recorded_membership_and_an_old_branch_by_its_key()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFanOut().AddPingJob().AddFlakyJob(), start: false);
        await using var scope = host.Host.Services.CreateAsyncScope();
        var fanOuts = scope.ServiceProvider.GetRequiredService<FanOutScheduler>();
        var existing = await host.Jobs.EnqueueAsync<Ping>(new Ticket("A"), new EnqueueOptions { IdempotencyKey = "k-a" });

        var id = await fanOuts.FanOut<Ping>([new Ticket("A"), new Ticket("B")], (p, _) => new FanOutBranchOptions { IdempotencyKey = $"k-{((Ticket)p).Code.ToLowerInvariant()}" })
            .FanIn<Flaky>().EnqueueAsync();

        var branches = (await fanOuts.GetAsync(id)).ShouldNotBeNull().Branches;
        branches[0].ShouldBe(existing);
        (await FanOutScheduler.FanOutsOfAsync(host.Storage, await host.Storage.GetJobAsync(branches[0]))).ShouldBe([id]);
        (await FanOutScheduler.FanOutsOfAsync(host.Storage, await host.Storage.GetJobAsync(branches[1]))).ShouldBe([id]);
        (await host.Storage.GetJobAsync(branches[1]))!.Tags["cronlyn.fan-out"].ShouldBe(id.ToString("N"));
        (await FanOutScheduler.FanOutsOfAsync(host.Storage, (await host.Storage.GetJobAsync(existing))! with { Tags = new Dictionary<string, string>(), IdempotencyKey = $"cronlyn-fan-out:{id:N}:3" }))
            .ShouldContain(id);
    }
}
