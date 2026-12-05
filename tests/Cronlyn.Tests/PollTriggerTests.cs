using Cronlyn.Engine;
using Cronlyn.Storage;
using Cronlyn.Tests.Payloads;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Tests;

/// <summary>The poll job of <c>job.RunOnPoll</c> (docs/integrations.md "Trigger a job by polling"): one job per new item, the cursor saved only after every item is enqueued.</summary>
public class PollTriggerTests
{
    [Fact]
    public async Task Each_poll_enqueues_the_new_items_and_saves_the_cursor_it_set()
    {
        var cursors = new List<string?>();
        IEnumerable<PollItem<Ticket>>[] polls = [[Item("a"), Item("b")], [Item("b"), Item("c")], [Item("c")]];
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob(job => job.RunOnPoll(TimeSpan.FromMinutes(1), (poll, _) =>
        {
            cursors.Add(poll.Cursor);
            poll.Cursor = cursors.Count == 3 ? poll.Cursor : $"after-{cursors.Count}";
            return Task.FromResult(polls[cursors.Count - 1]);
        })));

        var summaries = new List<string?>();
        for (var minute = 1; minute <= 3; minute++)
        {
            host.Clock.SetUtcNow(TestHost.Start.AddMinutes(minute));
            await host.RunUntilDoneAsync(maxClockMoves: 0);
            var run = (await host.Storage.QueryJobsAsync(new JobQuery { JobName = "flaky:poll", States = [JobState.Succeeded], Limit = 10 })).Items.MaxBy(j => j.DueAt)!;
            summaries.Add((await host.Storage.GetAttemptsAsync(run.Id)).Single().Metadata[RunReport.SummaryKey]);
        }

        var items = (await host.Storage.QueryJobsAsync(new JobQuery { JobName = "flaky", Limit = 10 })).Items;
        cursors.ShouldBe([null, "after-1", "after-2"]);
        summaries.ShouldBe(["2 items, 2 new jobs", "2 items, 1 new job", "1 item, 0 new jobs"]);
        (await host.Storage.GetValueAsync(PollTriggers.CursorScope, "flaky")).ShouldBe("after-2");
        items.Select(j => j.IdempotencyKey).Order().ShouldBe(["a", "b", "c"]);
    }

    [Fact]
    public async Task A_poll_with_an_empty_key_enqueues_nothing_and_keeps_the_cursor()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob(job => job.RunOnPoll(TimeSpan.FromMinutes(1), (poll, _) =>
        {
            poll.Cursor = "moved";
            return Task.FromResult<IEnumerable<PollItem<Ticket>>>([Item("a"), Item("")]);
        })));

        host.Clock.SetUtcNow(TestHost.Start.AddMinutes(1));
        await host.RunUntilDoneAsync(maxClockMoves: 0);

        var poll = (await host.Storage.QueryJobsAsync(new JobQuery { JobName = "flaky:poll", Limit = 10 })).Items.Single();
        (poll.State, await host.Storage.GetValueAsync(PollTriggers.CursorScope, "flaky")).ShouldBe((JobState.DeadLettered, null));
        (await host.Storage.CountJobsAsync(new JobQuery { JobName = "flaky" })).ShouldBe(0);
    }

    [Fact]
    public async Task A_poll_interval_under_one_second_fails_the_start()
    {
        var refusal = await Should.ThrowAsync<CronlynException>(() => TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob(job => job.RunOnPoll(
            TimeSpan.FromMilliseconds(999), (_, _) => Task.FromResult<IEnumerable<PollItem<Ticket>>>([])))));

        (refusal.Code, refusal.Message).ShouldBe((CronlynErrorCodes.InvalidRequest, "The job 'flaky' polls every 00:00:00.9990000, under the minimum interval of 1 second."));
    }

    [Fact]
    public async Task A_poll_every_second_is_allowed()
    {
        await using var host = await TestHost.StartAsync(cronlyn => cronlyn.AddFlakyJob(job => job.RunOnPoll(
            TimeSpan.FromSeconds(1), (_, _) => Task.FromResult<IEnumerable<PollItem<Ticket>>>([]))));

        (await host.Storage.GetRecurringJobAsync("flaky:poll")).ShouldNotBeNull().Schedule.Interval.ShouldBe(TimeSpan.FromSeconds(1));
    }

    private static PollItem<Ticket> Item(string key) => new(key, new Ticket(key, level: 0));
}
