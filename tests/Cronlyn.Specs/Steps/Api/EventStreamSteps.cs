using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cronlyn.Api;
using Cronlyn.Specs.Steps.Storage;
using Cronlyn.Storage;
using Cronlyn.Testing;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Cronlyn.Specs.Steps.Api;

/// <summary>
/// EventStream.feature: <c>GET /v1/events</c> on the MCP host (node "api"), the jobs run by the scenario's node (node "worker"), both over the
/// shared in-memory storage; EventStreamOnRedis.feature: the same over a Testcontainers Redis. Time moves one second at a time; each second waits for the node to be idle and for the API's change reader to
/// have read the storage once. A "then the stream has received" step waits for the events it names, then checks there are no others.
/// </summary>
[Binding]
[Scope(Feature = "Event stream")]
[Scope(Feature = "Event stream on Redis storage")]
public sealed partial class EventStreamSteps(CronlynTestContext context) : IAsyncDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    private readonly List<SseClient> _clients = [];
    private readonly List<(string Name, string Queue, string? Tenant, Dictionary<string, string>? Tags)> _planned = [];
    private HttpResponseMessage? _refused;
    private long _readsBefore;
    private string? _redis;
    private JobId _seeded;

    private SseClient Stream => _clients.Count > 0 ? _clients[^1] : throw new InvalidOperationException("No client follows the stream.");

    private IJobStorage Storage => _redis is null ? context.SharedInMemoryStorage : context.JobStorage;

    // ------------------------------------------------------------ the hosts

    [Given(@"^the HTTP API is mapped at ""([^""]+)"" on node ""api""$")]
    public void GivenTheApiIsMappedOnNodeApi(string path)
    {
        context.ApiPattern = path;
        context.SetCurrentTime(Start);
    }

    [Given(@"^the storage of nodes ""api"" and ""worker"" is the same Redis$")]
    public async Task GivenTheStorageIsTheSameRedis()
    {
        var redis = _redis = await TestDatabases.RedisAsync();
        context.Storage = c => c.UseRedis(redis);
    }

    [Given(@"^node ""worker"" shares the storage of node ""api""$")]
    public void GivenNodeWorkerSharesTheStorage() => context.Storage.ShouldBeNull("the MCP host and the nodes share the scenario's in-memory storage");

    [Given(@"^the clock of node ""worker"" is (\d+) seconds behind the clock of node ""api""$")]
    public void GivenTheClockOfTheWorkerLags(int seconds)
        => context.ServiceConfiguration.Add(services => services.AddSingleton<TimeProvider>(new LaggingClock(context.Clock, TimeSpan.FromSeconds(seconds))));

    // ------------------------------------------------------------ jobs

    [Given(@"^the job ""([^""]+)"" takes (\d+) seconds and succeeds$")]
    public void GivenTheJobTakesSeconds(string name, int seconds)
    {
        context.RegisterJob(name);
        context.Runs.SetBehaviour(name, run => run.BlockOn(Task.Delay(TimeSpan.FromSeconds(seconds), context.Clock, run.CancellationToken)));
    }

    [Given(@"^the job ""([^""]+)"" succeeds at once$")]
    public void GivenTheJobSucceedsAtOnce(string name) => context.RegisterJob(name);

    [Given(@"^the job ""([^""]+)"" throws ""([^""]+)"" on every attempt and retries (\d+) times? after (\d+) seconds$")]
    public void GivenTheJobThrows(string name, string exception, int retries, int seconds)
    {
        context.RegisterJob(name, job => job.Retry = RetryPolicy.Exponential(retries + 1, TimeSpan.FromSeconds(seconds)));
        var type = Type.GetType($"System.{exception}", throwOnError: true)!;
        context.Runs.Throw(name, () => (Exception)Activator.CreateInstance(type)!);
    }

    [Given(@"^the job ""([^""]+)"" is scheduled for ""([^""]+)""$")]
    public async Task GivenTheJobIsScheduled(string name, string at)
    {
        context.EnsureJobRegistered(name);
        await context.EnsureStartedAsync();
        context.LastJobId = await context.Scheduler.ScheduleAsync(name, null, CronlynTestContext.ParseTime(at));
    }

    [Given(@"^the job ""([^""]+)"" is enqueued in the queue ""([^""]+)"" with a time-to-live of (\d+) seconds$")]
    public async Task GivenTheJobIsEnqueuedWithATimeToLive(string name, string queue, int seconds)
    {
        context.RegisterJob(name, job => job.Queue = queue);
        await context.EnqueueAsync(name, options: new EnqueueOptions { TimeToLive = TimeSpan.FromSeconds(seconds) });
    }

    [Given(@"^the job ""([^""]+)"" succeeded at ""([^""]+)""$")]
    public async Task GivenTheJobSucceededAt(string name, string text)
    {
        if (_redis is not null)
        {
            // The Redis storage comes with the nodes; their first cycle (and its retention purge) is over before the job is stored.
            await context.WaitUntilIdleAsync();
        }

        var at = CronlynTestContext.ParseTime(text);
        var job = new NewJob { Id = new JobId(Guid.CreateVersion7(at)), JobName = name, State = JobState.Enqueued, CreatedAt = at, DueAt = at };
        await Storage.EnqueueAsync(job);
        var lease = (await Storage.TryAcquireAsync(new AcquireRequest
        {
            NodeId = "node-1", Now = at, Queues = ["default"], JobNames = [name], Roles = [], Limits = new Dictionary<string, ConcurrencyLimit>(),
        })).ShouldNotBeNull();
        (await Storage.CompleteAttemptAsync(lease, new AttemptCompletion { Outcome = AttemptOutcome.Succeeded, NewState = JobState.Succeeded, FinishedAt = at })).ShouldBeTrue();
        _seeded = job.Id;
    }

    // ------------------------------------------------------------ retention

    [Given(@"^the job retention is (\d+) days?$")]
    public void GivenTheJobRetentionIs(int days) => context.CronlynConfiguration.Add(c => c.Retention = TimeSpan.FromDays(days));

    /// <summary>The engine purges once a day: a day of (fake) time passes. The seeded job's changes are in the index before it.</summary>
    [When(@"^the retention cleanup runs$")]
    public async Task WhenTheRetentionCleanupRuns()
    {
        (await ChangeIndexAsync()).ShouldContain(m => m.StartsWith($"{_seeded}:", StringComparison.Ordinal));
        await context.AdvanceAsync(TimeSpan.FromDays(1));
    }

    [Then(@"^the Redis change index holds no entry for that job$")]
    public async Task ThenTheChangeIndexHoldsNoEntryForTheJob()
    {
        (await Storage.GetJobAsync(_seeded)).ShouldBeNull();
        (await ChangeIndexAsync()).ShouldNotContain(m => m.StartsWith($"{_seeded}:", StringComparison.Ordinal));
    }

    private async Task<string[]> ChangeIndexAsync()
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(_redis.ShouldNotBeNull());
        return [.. (await redis.GetDatabase().SortedSetRangeByRankAsync("{cronlyn}:changes")).Select(m => (string)m!)];
    }

    [Given(@"^the jobs ""([^""]+)"" in the queue ""([^""]+)"" with the tag ""([^""]+)"" ""([^""]+)"" for the tenant ""([^""]+)"", and ""([^""]+)"" in the queue ""([^""]+)"" for the tenant ""([^""]+)"", both succeed$")]
    public void GivenTwoJobsInQueues(string first, string firstQueue, string key, string value, string firstTenant, string second, string secondQueue, string secondTenant)
    {
        Plan(first, firstQueue, firstTenant, new Dictionary<string, string>(StringComparer.Ordinal) { [key] = value });
        Plan(second, secondQueue, secondTenant, null);
    }

    [Given(@"^the jobs ""([^""]+)"" for the tenant ""([^""]+)"" and ""([^""]+)"" for the tenant ""([^""]+)"" succeed$")]
    public void GivenTwoJobsForTenants(string first, string firstTenant, string second, string secondTenant)
    {
        Plan(first, "default", firstTenant, null);
        Plan(second, "default", secondTenant, null);
    }

    private void Plan(string name, string queue, string? tenant, Dictionary<string, string>? tags)
    {
        if (!context.RegisteredJobNames.Contains(name))
        {
            context.RegisterJob(name, job => job.Queue = queue);
        }

        _planned.Add((name, queue, tenant, tags));
    }

    [When(@"^the job ""([^""]+)"" is enqueued((?: with the tag ""[^""]+"" ""[^""]+"")?) and node ""worker"" (runs it|runs every attempt|starts it)$")]
    [Given(@"^the job ""([^""]+)"" is enqueued((?: with the tag ""[^""]+"" ""[^""]+"")?) and node ""worker"" (runs it|runs every attempt|starts it)$")]
    public async Task WhenTheJobIsEnqueuedAndRuns(string name, string tagPart, string how)
    {
        var tags = tagPart.Length == 0 ? null : new Dictionary<string, string>(StringComparer.Ordinal) { [tagPart.Split('"')[1]] = tagPart.Split('"')[3] };
        var id = await context.EnqueueAsync(name, options: new EnqueueOptions { Tags = tags });
        if (how == "starts it")
        {
            await context.WaitUntilIdleAsync();
            (await Storage.GetJobAsync(id)).ShouldNotBeNull().State.ShouldBe(JobState.Running);
            await SecondAsync(); // the reader reads the start
            return;
        }

        await RunUntilFinishedAsync(id);
    }

    [When(@"^both jobs are enqueued and node ""worker"" runs them$")]
    public async Task WhenBothJobsAreEnqueuedAndRun()
    {
        var ids = new List<JobId>();
        foreach (var (name, queue, tenant, tags) in _planned)
        {
            ids.Add(await context.EnqueueAsync(name, options: new EnqueueOptions { Queue = queue, Tenant = tenant, Tags = tags }));
        }

        foreach (var id in ids)
        {
            await RunUntilFinishedAsync(id);
        }
    }

    [When(@"^the job ""([^""]+)"" is cancelled$")]
    public async Task WhenTheJobIsCancelled(string name)
    {
        var job = (await context.FindLatestJobAsync(name)).ShouldNotBeNull();
        (await context.Scheduler.CancelAsync(job.Id)).ShouldBe(CancelResult.Cancelled);
        await SecondAsync();
    }

    [When(@"^the job ""([^""]+)"" succeeds while no client is connected$")]
    public async Task WhenTheJobSucceedsWhileNoClientIsConnected(string name)
    {
        (await ReaderAsync()).Streams.ShouldBe(0);
        await RunUntilFinishedAsync((await context.FindLatestJobAsync(name)).ShouldNotBeNull().Id);
    }

    [Given(@"^the job ""([^""]+)"" was enqueued and (?:succeeded|dead-lettered) while a client followed and read the ""([^""]+)"" event$")]
    public async Task GivenTheJobSucceededWhileAClientFollowed(string name, string kind)
    {
        context.EnsureJobRegistered(name);
        var client = await FollowAsync($"{context.ApiPattern}/v1/events?jobName={name}", "watcher", null);
        await RunUntilFinishedAsync(await context.EnqueueAsync(name));
        await context.UntilAsync(() => Task.FromResult(client.Events.Any(e => e.Kind == kind)), $"the client read the {kind} event");
        await DisconnectAsync();
    }

    [Given(@"^the job ""([^""]+)"" is retried by hand and node ""worker"" runs it again$")]
    public async Task GivenTheJobIsRetriedByHand(string name)
    {
        var job = (await context.FindLatestJobAsync(name)).ShouldNotBeNull();
        (await context.Scheduler.RetryAsync(job.Id)).ShouldBeTrue();
        await RunUntilFinishedAsync(job.Id);
    }

    // ------------------------------------------------------------ time

    [When(@"^(\d+) seconds pass((?: with no job change)?)$")]
    public async Task WhenSecondsPass(int seconds, string idle)
    {
        var reader = await ReaderAsync();
        _readsBefore = reader.Reads;
        for (var i = 0; i < seconds; i++)
        {
            await SecondAsync();
        }

        if (idle.Length > 0)
        {
            Stream.Events.ShouldBeEmpty();
        }
    }

    /// <summary>Moves the clock one second, waits for the node to be idle, then for the change reader's read of this second.</summary>
    private async Task SecondAsync()
    {
        context.Clock.Advance(TimeSpan.FromSeconds(1));
        await context.WaitUntilIdleAsync();
        var reader = await ReaderAsync();
        var now = context.Clock.GetUtcNow();
        if (reader.Streams > 0)
        {
            await context.UntilAsync(() => Task.FromResult(reader.LastReadAt >= now), $"the change reader read the storage at {now:O}");
        }
    }

    /// <summary>Moves time a second at a time until the job is finished, then one more second, so the reader reads its last change.</summary>
    private async Task RunUntilFinishedAsync(JobId id)
    {
        await context.WaitUntilIdleAsync();
        for (var i = 0; i < 120 && (await Storage.GetJobAsync(id)).ShouldNotBeNull().State is not (JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled or JobState.Expired or JobState.Skipped); i++)
        {
            await SecondAsync();
        }

        (await Storage.GetJobAsync(id))!.FinishedAt.ShouldNotBeNull();
        await SecondAsync();
    }

    // ------------------------------------------------------------ clients

    [When(@"^a client opens GET ""([^""]+)"" without valid credentials$")]
    public async Task WhenAClientOpensWithoutCredentials(string path)
    {
        using var http = await context.CreateMcpHttpClientAsync(token: null);
        await RefusedAsync(http, path, null);
    }

    [When(@"^a client opens GET ""([^""]+)"" with the key ""([^""]+)""((?: and the header ""Last-Event-ID"" ""[^""]+"")?)$")]
    public async Task WhenAClientOpens(string path, string key, string headerPart)
    {
        using var http = await ClientAsync(key);
        await RefusedAsync(http, path, headerPart.Length == 0 ? null : headerPart.Split('"')[3]);
    }

    private async Task RefusedAsync(HttpClient http, string path, string? lastEventId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        if (lastEventId is not null)
        {
            request.Headers.Add("Last-Event-ID", lastEventId);
        }

        _refused = await http.SendAsync(request);
        context.LastResult = _refused;
    }

    [Given(@"^a client follows GET ""([^""]+)"" with the key ""([^""]+)""$")]
    [When(@"^a client follows GET ""([^""]+)"" with the key ""([^""]+)""$")]
    public Task WhenAClientFollows(string path, string key) => FollowAsync(path, key, null);

    [When(@"^a client follows GET ""([^""]+)"" with the key ""([^""]+)"" for (\d+) seconds$")]
    public async Task WhenAClientFollowsFor(string path, string key, int seconds)
    {
        await FollowAsync(path, key, null);
        for (var i = 0; i < seconds; i++)
        {
            await SecondAsync();
        }
    }

    [Given(@"^(\d+) clients follow GET ""([^""]+)"" with the key ""([^""]+)""$")]
    public async Task GivenClientsFollow(int count, string path, string key)
    {
        for (var i = 0; i < count; i++)
        {
            await FollowAsync(path, key, null);
        }
    }

    [When(@"^the client follows GET ""([^""]+)"" again with the header ""Last-Event-ID"" set to the id of the ""([^""]+)"" event$")]
    public Task WhenTheClientFollowsAgain(string path, string kind) => FollowAsync(path, Stream.Key, IdOf(kind));

    [Given(@"^the client disconnects$")]
    public Task GivenTheClientDisconnects() => DisconnectAsync();

    private async Task DisconnectAsync()
    {
        await Stream.DisposeAsync();
        var reader = await ReaderAsync();
        await context.UntilAsync(() => Task.FromResult(reader.Streams == 0), "the API saw the client leave");
    }

    private async Task<SseClient> FollowAsync(string path, string key, string? lastEventId)
    {
        await context.EnsureStartedAsync();
        path = IdPlaceholder().Replace(path, m => IdOf(m.Groups[1].Value));
        var http = await ClientAsync(key);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        if (lastEventId is not null)
        {
            request.Headers.Add("Last-Event-ID", lastEventId);
        }

        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, response.StatusCode == HttpStatusCode.OK ? null : await response.Content.ReadAsStringAsync());
        var client = new SseClient(key, http, response, context.Clock);
        _clients.Add(client);
        return client;
    }

    private async Task<HttpClient> ClientAsync(string key)
    {
        var http = await context.CreateMcpHttpClientAsync(token: null);
        http.DefaultRequestHeaders.Add(CronlynApiKeys.Header, context.ApiKeyValues[key]);
        return http;
    }

    private string IdOf(string kind) => _clients.SelectMany(c => c.Events).Last(e => e.Kind == kind).Id;

    [GeneratedRegex(@"\{id of the (\w+) event\}")]
    private static partial Regex IdPlaceholder();

    private async Task<JobChangeReader> ReaderAsync() => (await context.EnsureMcpHostAsync()).Services.GetRequiredService<JobChangeReader>();

    // ------------------------------------------------------------ security

    [Given(@"^an Authorize rule lets the key ""([^""]+)"" see only the tenant ""([^""]+)""$")]
    public void GivenAnAuthorizeRuleLetsTheKeySeeOnlyTheTenant(string key, string tenant)
        => context.ConfigureSecurity(s => s.Authorize((user, _, job) => user.Identity?.Name != "api-key:" + key || job.Tenant == tenant));

    // ------------------------------------------------------------ assertions

    [Then(@"^the response is HTTP (\d+) and the problem has the code ""([^""]+)""((?: and a fix naming ""[^""]+"")?)$")]
    public async Task ThenTheResponseIsAProblem(int status, string code, string fixPart)
    {
        var response = _refused.ShouldNotBeNull();
        var body = await response.Content.ReadAsStringAsync();
        ((int)response.StatusCode).ShouldBe(status, body);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var problem = JsonNode.Parse(body)!;
        problem["code"]!.GetValue<string>().ShouldBe(code);
        problem["status"]!.GetValue<int>().ShouldBe(status);
        problem["fix"]!.GetValue<string>().ShouldContain(fixPart.Length == 0 ? "" : fixPart.Split('"')[1]);
    }

    [Then(@"^the response has the content type ""([^""]+)""$")]
    public void ThenTheResponseHasTheContentType(string type) => Stream.Response.Content.Headers.ContentType!.MediaType.ShouldBe(type);

    [StepDefinition(@"^the stream has received (\d+) events? ""job""(?:, in order)?: (.+)$")]
    public async Task ThenTheStreamHasReceivedEvents(int count, string list)
    {
        var events = await EventsAsync(count);
        var expected = ExpectedEvent().Matches(list);
        expected.Count.ShouldBe(count, list);
        for (var i = 0; i < count; i++)
        {
            var (match, actual) = (expected[i], events[i]);
            actual.Kind.ShouldBe(match.Groups["kind"].Value);
            if (match.Groups["attempt"].Success)
            {
                actual.Data["attempt"]!.GetValue<int>().ShouldBe(int.Parse(match.Groups["attempt"].Value, System.Globalization.CultureInfo.InvariantCulture));
            }

            if (match.Groups["outcome"].Success)
            {
                actual.Data["outcome"]!.GetValue<string>().ShouldBe(match.Groups["outcome"].Value);
            }

            if (match.Groups["next"].Success)
            {
                DateTimeOffset.Parse(actual.Data["nextAttemptAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture)
                    .ShouldBe(CronlynTestContext.ParseTime(match.Groups["next"].Value));
            }

            if (match.Groups["exception"].Success)
            {
                actual.Data["exceptionType"]!.GetValue<string>().ShouldBe(match.Groups["exception"].Value);
            }
        }
    }

    [GeneratedRegex(@"""(?<kind>[A-Za-z]+)""(?: with attempt (?<attempt>\d+))?(?: and the outcome ""(?<outcome>\w+)"")?(?: and the next attempt at ""(?<next>[^""]+)"")?(?: and the exception type ""(?<exception>[^""]+)"")?")]
    private static partial Regex ExpectedEvent();

    [Then(@"^the stream has received (\d+) events? ""job""$")]
    public Task ThenTheStreamHasReceivedCount(int count) => EventsAsync(count);

    [Then(@"^the stream has received (\d+) events ""job"", both for the tenant ""([^""]+)""$")]
    public async Task ThenTheStreamHasReceivedEventsForTheTenant(int count, string tenant)
    {
        foreach (var e in await EventsAsync(count))
        {
            e.Data["tenant"]!.GetValue<string>().ShouldBe(tenant);
        }
    }

    [Then(@"^the stream has received events only for the job ""([^""]+)""$")]
    public async Task ThenTheStreamHasReceivedEventsOnlyFor(string name)
    {
        // Each job sends Started then Succeeded.
        foreach (var e in await EventsAsync(2))
        {
            e.Data["jobName"]!.GetValue<string>().ShouldBe(name);
        }
    }

    [Then(@"^each event carries the job id, the job name ""([^""]+)"", the queue ""([^""]+)"" and the tag ""([^""]+)"" ""([^""]+)""$")]
    public void ThenEachEventCarries(string name, string queue, string key, string value)
    {
        Stream.Events.ShouldNotBeEmpty();
        foreach (var e in Stream.Events)
        {
            e.Data["jobId"]!.GetValue<string>().ShouldBe(context.LastJobId!.Value.ToString());
            e.Data["jobName"]!.GetValue<string>().ShouldBe(name);
            e.Data["queue"]!.GetValue<string>().ShouldBe(queue);
            e.Data["tags"]![key]!.GetValue<string>().ShouldBe(value);
        }
    }

    [Then(@"^each event has an id$")]
    public void ThenEachEventHasAnId()
    {
        foreach (var e in Stream.Events)
        {
            JobChangeCursor.TryParse(e.Id, out var cursor).ShouldBeTrue(e.Id);
            cursor.Kind.ToString().ShouldBe(e.Kind);
        }
    }

    [Then(@"^the stream has received (\d+) comment lines? "": ping""$")]
    public async Task ThenTheStreamHasReceivedPings(int count)
    {
        await context.UntilAsync(() => Task.FromResult(Stream.Pings >= count), $"the stream received {count} pings");
        Stream.Pings.ShouldBe(count);
    }

    [Then(@"^node ""api"" has read the storage changes (\d+) times$")]
    public async Task ThenTheApiHasReadTheChanges(int count)
    {
        // The reads of the last "N seconds pass": the first stream's read of the changes already stored came before.
        ((await ReaderAsync()).Reads - _readsBefore).ShouldBe(count);
    }

    [Then(@"^the document has the operation ""([^""]+)"" on GET ""/v1([^""]+)"" with the response content type ""([^""]+)""$")]
    public async Task ThenTheDocumentHasTheOperation(string operationId, string path, string type)
    {
        var document = JsonNode.Parse(await context.ResultAs<HttpResponseMessage>().Content.ReadAsStringAsync())!;
        var operation = document["paths"]![path]!["get"]!;
        operation["operationId"]!.GetValue<string>().ShouldBe(operationId);
        operation["responses"]!["200"]!["content"]!.AsObject().Select(c => c.Key).ShouldBe([type]);
    }

    /// <summary>Waits until the stream has <paramref name="count"/> events, then checks it has no more.</summary>
    private async Task<IReadOnlyList<SseEvent>> EventsAsync(int count)
    {
        await context.UntilAsync(() => Task.FromResult(Stream.Events.Count >= count), $"the stream received {count} events");
        var events = Stream.Events;
        events.Count.ShouldBe(count, string.Join("\n", events.Select(e => e.Data.ToJsonString())));
        return events;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
        {
            await client.DisposeAsync();
        }

        _refused?.Dispose();
    }

    /// <summary>One SSE event as the client parsed it.</summary>
    private sealed record SseEvent(string Id, string Kind, JsonNode Data);

    /// <summary>A client reading an SSE body line by line in the background; each event or comment wakes <see cref="TestClock.UntilAsync"/>.</summary>
    private sealed class SseClient : IAsyncDisposable
    {
        private readonly List<SseEvent> _events = [];
        private readonly HttpClient _http;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _reading;
        private int _pings;

        public SseClient(string key, HttpClient http, HttpResponseMessage response, TestClock clock)
        {
            Key = key;
            _http = http;
            Response = response;
            _reading = Task.Run(() => ReadAsync(clock));
        }

        public string Key { get; }

        public HttpResponseMessage Response { get; }

        public IReadOnlyList<SseEvent> Events
        {
            get
            {
                lock (_events)
                {
                    return [.. _events];
                }
            }
        }

        public int Pings => Volatile.Read(ref _pings);

        private async Task ReadAsync(TestClock clock)
        {
            try
            {
                using var reader = new StreamReader(await Response.Content.ReadAsStreamAsync(_stop.Token));
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    if (line.Length > 0)
                    {
                        if (line == ": ping")
                        {
                            Interlocked.Increment(ref _pings);
                            clock.Pulse();
                        }
                        else if (line.IndexOf(": ", StringComparison.Ordinal) is var colon and > 0)
                        {
                            fields[line[..colon]] = line[(colon + 2)..];
                        }

                        continue;
                    }

                    if (fields.TryGetValue("data", out var data))
                    {
                        fields["event"].ShouldBe("job");
                        var json = JsonNode.Parse(data)!;
                        lock (_events)
                        {
                            _events.Add(new SseEvent(fields["id"], json["kind"]!.GetValue<string>(), json));
                        }

                        clock.Pulse();
                    }

                    fields.Clear();
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // disconnected
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }

            await _stop.CancelAsync();
            Response.Dispose();
            await _reading;
            _http.Dispose();
            _stop.Dispose();
        }
    }

    /// <summary>The scenario's clock, behind by <paramref name="lag"/>: what a node whose clock lags reads; its timers run on the scenario's clock.</summary>
    private sealed class LaggingClock(TestClock clock, TimeSpan lag) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow() - lag;

        public override long GetTimestamp() => clock.GetTimestamp();

        public override long TimestampFrequency => clock.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => clock.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => clock.CreateTimer(callback, state, dueTime, period);
    }
}
