using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>A helpdesk ticket: the payload of <c>sync-ticket</c>.</summary>
public sealed record Ticket(string Id, int Version, DateTimeOffset UpdatedAt);

/// <summary>The helpdesk API a poll reads, resolved from <see cref="PollContext.Services"/>.</summary>
public interface IHelpdesk
{
    Task<IReadOnlyList<Ticket>> UpdatedSinceAsync(string? cursor, CancellationToken cancellationToken);
}

/// <summary>A job that does nothing with its ticket: the scenarios assert the jobs created, not their runs.</summary>
public sealed class TicketJob : IJob<Ticket>
{
    public Task ExecuteAsync(Ticket payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The helpdesk's state, shared by every node: its tickets, the scripted answers and failures, and each call with the cursor it got.</summary>
public sealed class FakeHelpdesk
{
    public List<Ticket> Tickets { get; } = [];

    /// <summary>The cursor of each call, in call order.</summary>
    public ConcurrentQueue<string?> Calls { get; } = new();

    /// <summary>The scoped instance each call went through.</summary>
    public ConcurrentQueue<ScopedHelpdesk> Instances { get; } = new();

    /// <summary>By call number (1-based), the tickets to return instead of those updated since the cursor; null to read them.</summary>
    public Func<int, IReadOnlyList<Ticket>?>? Script { get; set; }

    public int? ThrowOnCall { get; set; }

    /// <summary>While true, the poll returns its items with an empty key.</summary>
    public bool EmptyKeys { get; set; }

    internal IReadOnlyList<Ticket> Read(string? cursor)
    {
        Calls.Enqueue(cursor);
        var call = Calls.Count;
        if (call == ThrowOnCall)
        {
            throw new HttpRequestException("The helpdesk answered HTTP 503.");
        }

        if (Script?.Invoke(call) is { } scripted)
        {
            return scripted;
        }

        var since = cursor is null ? DateTimeOffset.MinValue : DateTimeOffset.Parse(cursor, CultureInfo.InvariantCulture);
        return [.. Tickets.Where(t => t.UpdatedAt > since).OrderBy(t => t.UpdatedAt)];
    }
}

/// <summary>The helpdesk client, scoped: each poll execution gets its own, disposed with the execution's scope.</summary>
public sealed class ScopedHelpdesk(FakeHelpdesk helpdesk) : IHelpdesk, IDisposable
{
    public bool Disposed { get; private set; }

    public Task<IReadOnlyList<Ticket>> UpdatedSinceAsync(string? cursor, CancellationToken cancellationToken)
    {
        helpdesk.Instances.Enqueue(this);
        return Task.FromResult(helpdesk.Read(cursor));
    }

    public void Dispose() => Disposed = true;
}

/// <summary>PollTriggers.feature: <c>job.RunOnPoll</c> reading a fake helpdesk under the scenario's FakeTimeProvider, on the shared in-memory storage.</summary>
[Binding]
[Scope(Feature = "Poll triggers")]
public sealed class PollTriggerSteps(CronlynTestContext context)
{
    private static readonly DateTimeOffset DefaultUpdate = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeHelpdesk _helpdesk = new();

    // ---------------------------------------------------------------- setup

    [Given(@"^the job ""([^""]+)"" polls the fake helpdesk every minute from (\S+), keyed by ticket id and version, with the last update time as cursor$")]
    public void GivenTheJobPolls(string job, string start)
    {
        context.SetCurrentTime(CronlynTestContext.ParseTime(start));
        context.ServiceConfiguration.Add(services =>
        {
            services.AddSingleton(_helpdesk);
            services.AddScoped<IHelpdesk, ScopedHelpdesk>();
        });
        AddPollingJob(job, TimeSpan.FromMinutes(1));
    }

    [Given(@"^the job ""([^""]+)"" polls the fake helpdesk every (\d+) milliseconds$")]
    public void GivenTheJobPollsEvery(string job, int milliseconds) => AddPollingJob(job, TimeSpan.FromMilliseconds(milliseconds));

    [Given(@"^the helpdesk has the tickets ""([^""]+)"" and ""([^""]+)""$")]
    public void GivenTheTickets(string first, string second)
    {
        _helpdesk.Tickets.Add(new Ticket(first, 1, DefaultUpdate));
        _helpdesk.Tickets.Add(new Ticket(second, 1, DefaultUpdate.AddMinutes(1)));
    }

    [Given(@"^the helpdesk has the ticket ""([^""]+)""$")]
    public void GivenTheTicket(string id) => _helpdesk.Tickets.Add(new Ticket(id, 1, DefaultUpdate));

    [Given(@"^the helpdesk has the ticket ""([^""]+)"" updated at (\S+)$")]
    [When(@"^the helpdesk gets the ticket ""([^""]+)"" updated at (\S+)$")]
    public void GivenTheTicketUpdatedAt(string id, string time) => _helpdesk.Tickets.Add(new Ticket(id, 1, CronlynTestContext.ParseTime(time)));

    [Given(@"^the poll returns the item keyed ""([^""]+)"" on every call$")]
    public void GivenTheSameItemEveryCall(string key) => _helpdesk.Script = _ => [TicketFor(key)];

    [Given(@"^the poll returns the item keyed ""([^""]+)"", then the item keyed ""([^""]+)""$")]
    public void GivenTwoVersions(string first, string second) => _helpdesk.Script = call => [TicketFor(call == 1 ? first : second)];

    [Given(@"^the poll returns the item keyed ""([^""]+)"" again on its second call, with the ticket ""([^""]+)""$")]
    public void GivenAnItemAgain(string key, string ticket)
        => _helpdesk.Script = call => call == 2 ? [TicketFor(key), new Ticket(ticket, 1, DefaultUpdate.AddMinutes(2))] : null;

    [Given(@"^the poll throws an HttpRequestException on its second call$")]
    public void GivenThePollThrows() => _helpdesk.ThrowOnCall = 2;

    [Given(@"^the poll returns an item with an empty key$")]
    public void GivenAnEmptyKey()
    {
        _helpdesk.Tickets.Add(new Ticket("T-1", 1, DefaultUpdate));
        _helpdesk.EmptyKeys = true;
    }

    [Given(@"^the poll resolves a scoped IHelpdesk from poll\.Services$")]
    public void GivenAScopedHelpdesk()
    {
        // The Background's poll already does: IHelpdesk is scoped, and the poll resolves it from poll.Services.
    }

    [Given(@"^the storage refuses the enqueue of ""([^""]+)"" once$")]
    public void GivenTheStorageRefuses(string ticket)
    {
        var storage = DispatchProxy.Create<IJobStorage, RefusingOnceStorage>();
        ((RefusingOnceStorage)(object)storage).Inner = context.ProbedStorage;
        ((RefusingOnceStorage)(object)storage).RefusedKeyPrefix = ticket + ":";
        context.ServiceConfiguration.Add(services => services.RemoveAll<IJobStorage>().AddSingleton(storage));
    }

    [Given(@"^(\d+) nodes run the job ""[^""]+"" with the same poll$")]
    public void GivenNodes(int count) => context.NodeCount = count;

    // ---------------------------------------------------------------- time and operations

    [Given(@"^(\d+) minutes? (?:has|have) passed$")]
    [When(@"^(\d+) minutes? pass(?:es)?$")]
    public Task WhenMinutesPass(int minutes) => context.AdvanceAsync(TimeSpan.FromMinutes(minutes));

    [When(@"^the recurring job ""([^""]+)"" is paused$")]
    public async Task WhenPaused(string name)
    {
        await context.EnsureStartedAsync();
        await context.Scheduler.PauseRecurringAsync(name);
    }

    [When(@"^the recurring job ""([^""]+)"" is triggered$")]
    public async Task WhenTriggered(string name)
    {
        await context.Scheduler.TriggerRecurringAsync(name);
        await context.WaitUntilIdleAsync();
    }

    // Scoped, so it wins over the shared step, which lets the start's exception propagate.
    [When(@"^the application starts$")]
    public async Task WhenTheApplicationStarts()
    {
        try
        {
            await context.EnsureStartedAsync();
        }
        catch (CronlynException exception)
        {
            context.LastException = exception;
        }
    }

    // ---------------------------------------------------------------- jobs

    [Then(@"^(\d+) ""([^""]+)"" jobs? exists?$")]
    public async Task ThenJobsExist(int count, string job) => (await JobsAsync(job)).Count.ShouldBe(count);

    [Then(@"^no ""([^""]+)"" job exists$")]
    public async Task ThenNoJobExists(string job) => (await JobsAsync(job)).ShouldBeEmpty();

    [Then(@"^(\d+) ""([^""]+)"" jobs exist, (?:with the payloads of|one for) ""([^""]+)"" and (?:one for )?""([^""]+)""$")]
    public async Task ThenJobsExistFor(int count, string job, string first, string second)
    {
        var jobs = await JobsAsync(job);
        jobs.Count.ShouldBe(count);
        string[] expected = [first, second];
        jobs.Select(j => JsonSerializer.Deserialize<Ticket>(j.Payload!, JsonSerializerOptions.Web)!.Id).Order(StringComparer.Ordinal).ShouldBe(expected);
    }

    // ---------------------------------------------------------------- poll calls

    [Then(@"^the poll was called once, with no cursor$")]
    public void ThenCalledOnceWithNoCursor() => _helpdesk.Calls.ShouldHaveSingleItem().ShouldBeNull();

    [Then(@"^the poll was called once(?: across the \d+ nodes)?$")]
    public void ThenCalledOnce() => _helpdesk.Calls.Count.ShouldBe(1);

    [Then(@"^the poll was never called$")]
    public void ThenNeverCalled() => _helpdesk.Calls.ShouldBeEmpty();

    [Then(@"^the (second|third) poll was called with the cursor ""([^""]+)""$")]
    public void ThenThePollGotTheCursor(string ordinal, string cursor) => _helpdesk.Calls.ElementAt(Index(ordinal)).ShouldBe(cursor);

    [Then(@"^the poll after the restart was called with the cursor ""([^""]+)""$")]
    public void ThenThePollAfterTheRestartGotTheCursor(string cursor)
    {
        _helpdesk.Calls.Count.ShouldBe(2);
        _helpdesk.Calls.Last().ShouldBe(cursor);
    }

    [Then(@"^each poll got its own IHelpdesk instance, disposed after the poll$")]
    public void ThenEachPollGotItsOwnInstance()
    {
        _helpdesk.Calls.Count.ShouldBe(2);
        _helpdesk.Instances.Distinct().Count().ShouldBe(2);
        _helpdesk.Instances.ShouldAllBe(i => i.Disposed);
    }

    // ---------------------------------------------------------------- the poll job and the cursor

    [Then(@"^the (first|second) execution of ""([^""]+)"" is dead-lettered$")]
    public async Task ThenTheExecutionIsDeadLettered(string ordinal, string job)
        => (await ExecutionAsync(job, Index(ordinal))).State.ShouldBe(JobState.DeadLettered);

    [Then(@"^the (first|second) execution of ""([^""]+)"" is dead-lettered with ""([^""]+)""$")]
    public async Task ThenTheExecutionIsDeadLetteredWith(string ordinal, string job, string exceptionType)
    {
        var execution = await ExecutionAsync(job, Index(ordinal));
        execution.State.ShouldBe(JobState.DeadLettered);
        (await context.JobStorage.GetAttemptsAsync(execution.Id)).ShouldHaveSingleItem().ExceptionType.ShouldBe(exceptionType);
    }

    [Then(@"^the execution of ""([^""]+)"" is dead-lettered with ""([^""]+)"" saying an item key is empty$")]
    public async Task ThenTheExecutionIsRefused(string job, string code)
    {
        var execution = (await JobsAsync(job)).ShouldHaveSingleItem();
        execution.State.ShouldBe(JobState.DeadLettered);
        execution.ErrorCode.ShouldBe(code);
        var attempt = (await context.JobStorage.GetAttemptsAsync(execution.Id)).ShouldHaveSingleItem();
        attempt.ExceptionMessage.ShouldBe("An item key is empty in the poll of the job 'sync-ticket'; nothing was enqueued.");
    }

    [Then(@"^the summary of the second ""([^""]+)"" execution is ""([^""]+)""$")]
    public async Task ThenTheSummaryIs(string job, string summary)
    {
        var execution = await ExecutionAsync(job, 1);
        (await context.JobStorage.GetAttemptsAsync(execution.Id)).ShouldHaveSingleItem().Summary.ShouldBe(summary);
    }

    [Then(@"^the saved cursor is ""([^""]+)""$")]
    public async Task ThenTheSavedCursorIs(string cursor) => (await SavedCursorAsync()).ShouldBe(cursor);

    [Then(@"^no cursor is saved$")]
    public async Task ThenNoCursorIsSaved() => (await SavedCursorAsync()).ShouldBeNull();

    [Then(@"^the recurring job ""([^""]+)"" is listed with an interval of 1 minute$")]
    public async Task ThenTheRecurringJobIsListed(string name)
    {
        await context.EnsureStartedAsync();
        var recurring = (await context.Scheduler.QueryRecurringJobsAsync()).Items.Where(r => r.Name == name).ShouldHaveSingleItem();
        recurring.JobName.ShouldBe(name);
        recurring.Schedule.Interval.ShouldBe(TimeSpan.FromMinutes(1));
    }

    [Then(@"^startup fails with ""([^""]+)"" naming the job ""([^""]+)"" and the minimum interval of 1 second$")]
    public void ThenStartupFails(string code, string job)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The job '{job}' polls every 00:00:00.5000000, under the minimum interval of 1 second.");
    }

    // ---------------------------------------------------------------- helpers

    private void AddPollingJob(string job, TimeSpan every)
        => context.CronlynConfiguration.Add(c => c.AddJob<TicketJob, Ticket>(job, j => j.RunOnPoll(every, async (poll, cancellationToken) =>
        {
            var tickets = await poll.Services.GetRequiredService<IHelpdesk>().UpdatedSinceAsync(poll.Cursor, cancellationToken);
            poll.Cursor = tickets is [.., var last] ? last.UpdatedAt.ToString("O", CultureInfo.InvariantCulture) : poll.Cursor;
            return tickets.Select(t => new PollItem<Ticket>(_helpdesk.EmptyKeys ? "" : $"{t.Id}:{t.Version}", t));
        })));

    /// <summary>The ticket whose poll item has <paramref name="key"/> (<c>id:version</c>).</summary>
    private static Ticket TicketFor(string key)
    {
        var parts = key.Split(':');
        return new Ticket(parts[0], int.Parse(parts[1], CultureInfo.InvariantCulture), DefaultUpdate);
    }

    private static int Index(string ordinal) => ordinal switch { "first" => 0, "second" => 1, _ => 2 };

    private async Task<IReadOnlyList<JobExecution>> JobsAsync(string job)
    {
        await context.EnsureStartedAsync();
        return (await context.JobStorage.QueryJobsAsync(new JobQuery { JobName = job, Limit = 100 })).Items;
    }

    /// <summary>The executions of <paramref name="job"/> in creation order (the poll's occurrences are a minute apart), at <paramref name="index"/>.</summary>
    private async Task<JobExecution> ExecutionAsync(string job, int index)
        => (await JobsAsync(job)).OrderBy(j => j.CreatedAt).ElementAt(index);

    private async Task<string?> SavedCursorAsync()
    {
        await context.EnsureStartedAsync();
        return await context.JobStorage.GetValueAsync("cronlyn-poll", "sync-ticket");
    }
}

/// <summary>The scenario's storage, except that it refuses, once, a batch holding an item key that starts with <see cref="RefusedKeyPrefix"/>.</summary>
public class RefusingOnceStorage : DispatchProxy
{
    private int _refused;

    internal IJobStorage Inner { get; set; } = null!;

    public string RefusedKeyPrefix { get; set; } = "";

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(IJobStorage.EnqueueBatchAsync)
            && ((IReadOnlyList<NewJob>)args![0]!).Any(j => j.IdempotencyKey?.StartsWith(RefusedKeyPrefix, StringComparison.Ordinal) == true)
            && Interlocked.Exchange(ref _refused, 1) == 0)
        {
            return Task.FromException<IReadOnlyList<EnqueueResult>>(new InvalidOperationException("The storage refused the batch."));
        }

        try
        {
            return targetMethod.Invoke(Inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Throw(inner);
            throw;
        }
    }
}
