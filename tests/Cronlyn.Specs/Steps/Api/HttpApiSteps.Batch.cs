using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cronlyn.Api;
using Cronlyn.Specs.Steps.Shared;
using Cronlyn.Storage;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Api;

// BatchEnqueue.feature: IJobScheduler.EnqueueManyAsync in process (the API host's scheduler, which stores jobs and runs none), over
// POST /v1/jobs/batch, and from a client-mode application. Time is a FakeTimeProvider set to 2026-12-05T09:00:00Z.
public sealed partial class HttpApiSteps
{
    private IReadOnlyList<JobId>? _batchIds;
    private JobId? _keyedJobId;
    private readonly List<int> _statuses = [];
    private readonly List<(string Method, string Path)> _clientRequests = [];
    private string? _batchClientKey;
    private JobRequest? _batchRequest;

    [Given(@"^the job class RebuildIndexJob, which takes no payload, is registered as ""([^""]+)""$")]
    public void GivenTheJobClassRebuildIndexJobIsRegistered(string name)
        => context.McpCronlynConfiguration.Add(cronlyn => cronlyn.AddJob<RebuildIndexJob>(name));

    [When(@"^the application builds JobRequest\.Create<RebuildIndexJob>\(runAt: ""([^""]+)""\)$")]
    public void WhenTheApplicationBuildsARequest(string runAt)
        => _batchRequest = JobRequest.Create<RebuildIndexJob>(runAt: DateTimeOffset.Parse(runAt, CultureInfo.InvariantCulture));

    [Then(@"^the request's JobName is ""([^""]+)"" until it is enqueued$")]
    public void ThenTheRequestsJobNameIs(string jobName) => _batchRequest.ShouldNotBeNull().JobName.ShouldBe(jobName);

    [When(@"^the application calls EnqueueManyAsync with that request$")]
    public async Task WhenTheApplicationEnqueuesThatRequest()
        => _batchIds = await (await HostSchedulerAsync()).EnqueueManyAsync([_batchRequest.ShouldNotBeNull()]);

    [Given(@"^the job types ""([^""]+)"" with the payload schema \{""orderId"": ""integer""\} and ""([^""]+)"" are registered$")]
    public void GivenTheJobTypesAreRegistered(string importOrder, string other)
    {
        context.SetCurrentTime(DateTimeOffset.Parse("2026-12-05T09:00:00Z", CultureInfo.InvariantCulture));
        context.McpCronlynConfiguration.Add(cronlyn => cronlyn.AddJob<ImportOrderJob, ImportOrder>(importOrder));
        context.RegisterJob(other);
    }

    [Given(@"^the job types ""([^""]+)"" and ""([^""]+)"" are exposed$")]
    public void GivenTheJobTypesAreExposed(string first, string second) => context.McpExposedJobs = [first, second];

    [Given(@"^the job type ""([^""]+)"" is registered and not exposed$")]
    public void GivenTheJobTypeIsNotExposed(string name)
    {
        context.RegisterJob(name);
        (context.McpExposedJobs ?? []).ShouldNotContain(name);
    }

    [Given(@"^MaxChangesPerMinute is (\d+)$")]
    public void GivenMaxChangesPerMinute(int limit) => context.McpConfiguration.Add(s => s.MaxChangesPerMinute = limit);

    [Given(@"^the job ""([^""]+)"" \{""orderId"": (\d+)\} was enqueued with the idempotency key ""([^""]+)""$")]
    public async Task GivenTheJobWasEnqueuedWithTheKey(string name, int orderId, string key)
        => _keyedJobId = await (await HostSchedulerAsync()).EnqueueAsync(name, OrderPayload(orderId), new EnqueueOptions { IdempotencyKey = key });

    [Given(@"^an application in client mode that uses the API with the key ""([^""]+)"" holding ""([^""]+)""$")]
    public void GivenAClientModeApplication(string key, string permissions)
    {
        if (context.ApiKeyValues.Count == 0)
        {
            context.McpDefaultPermissions = true;
            context.ConfigureSecurity(s => s.AddApiKeys(context.ApiKeys.Root));
        }

        var value = context.ApiKeyValues[key] = CronlynApiKeys.NewKey();
        context.ApiKeys.Add(key, CronlynApiKeys.Hash(value), permissions);
        _batchClientKey = key;
    }

    // ------------------------------------------------------------ in process

    [When(@"^the application calls EnqueueManyAsync with ""([^""]+)"" \{""orderId"": (\d+)\}, ""([^""]+)"" \{""orderId"": (\d+)\} and ""([^""]+)"" \{\} at ""([^""]+)""$")]
    public async Task WhenTheApplicationEnqueuesMany(string first, int firstOrder, string second, int secondOrder, string third, string runAt)
    {
        first.ShouldBe(second);
        _batchIds = await (await HostSchedulerAsync()).EnqueueManyAsync(
        [
            JobRequest.Create<ImportOrderJob>(new ImportOrder { OrderId = firstOrder }),
            JobRequest.Create<ImportOrderJob>(new ImportOrder { OrderId = secondOrder }),
            new JobRequest(third, JsonElement.Parse("{}"), runAt: DateTimeOffset.Parse(runAt, CultureInfo.InvariantCulture)),
        ]);
    }

    [When(@"^the application calls EnqueueManyAsync with ""([^""]+)"" \{""orderId"": (\d+)\}, ""([^""]+)"" \{""orderId"": (\d+)\} and ""([^""]+)"" \{""orderId"": ""([^""]+)""\}$")]
    public async Task WhenTheApplicationEnqueuesManyWithAnInvalidJob(string first, int firstOrder, string second, int secondOrder, string third, string invalid)
    {
        var scheduler = await HostSchedulerAsync();
        context.LastException = await Should.ThrowAsync<CronlynException>(() => scheduler.EnqueueManyAsync(
        [
            new JobRequest(first, OrderPayload(firstOrder)),
            new JobRequest(second, OrderPayload(secondOrder)),
            new JobRequest(third, JsonElement.Parse($$"""{"orderId": "{{invalid}}"}""")),
        ]));
    }

    [Then(@"^it gets (\d+) job ids, in that order$")]
    public async Task ThenItGetsTheJobIdsInOrder(int count)
    {
        _batchIds.ShouldNotBeNull().Count.ShouldBe(count);
        var scheduler = await HostSchedulerAsync();
        var jobs = new List<JobExecution>();
        foreach (var id in _batchIds)
        {
            jobs.Add((await scheduler.GetJobAsync(id)).ShouldNotBeNull());
        }

        jobs.Select(j => (j.JobName, j.Payload)).ShouldBe(
        [
            ("import-order", """{"orderId":981}"""),
            ("import-order", """{"orderId":982}"""),
            ("send-report", "{}"),
        ]);
    }

    [Then(@"^the job ""([^""]+)"" with the payload \{""orderId"": (\d+)\} is ""([^""]+)""$")]
    public async Task ThenTheJobWithThePayloadIs(string name, int orderId, string state)
    {
        var job = (await StoredAsync()).Where(j => j.JobName == name && j.Payload == $$"""{"orderId":{{orderId}}}""").ShouldHaveSingleItem();
        job.State.ShouldBe(Enum.Parse<JobState>(state));
    }

    [Then(@"^the job ""([^""]+)"" is ""([^""]+)"" for ""([^""]+)""$")]
    public async Task ThenTheJobIsFor(string name, string state, string dueAt)
    {
        var job = (await StoredAsync()).Where(j => j.JobName == name).ShouldHaveSingleItem();
        (job.State, job.DueAt).ShouldBe((Enum.Parse<JobState>(state), DateTimeOffset.Parse(dueAt, CultureInfo.InvariantCulture)));
    }

    [Then(@"^the call fails with the code ""([^""]+)"" and a message starting with ""([^""]+)""$")]
    public void ThenTheCallFails(string code, string start)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldStartWith(start);
    }

    [Then(@"^(\d+) jobs are stored$")]
    public async Task ThenJobsAreStored(int count) => (await StoredAsync()).Count.ShouldBe(count);

    // ------------------------------------------------------------ HTTP

    [When(@"^a client sends POST ""([^""]+)"" with the key ""([^""]+)"" and (\d+) jobs? ""([^""]+)""$")]
    public async Task WhenAClientSendsABatch(string path, string key, int count, string name)
    {
        var jobs = new JsonArray();
        for (var i = 0; i < count; i++)
        {
            jobs.Add(new JsonObject { ["jobName"] = name });
        }

        await SendAsync("POST", path, key, new JsonObject { ["jobs"] = jobs }.ToJsonString());
        _statuses.Add(Status());
    }

    [Then(@"^the response is HTTP (\d+) with (\d+) jobs, each with ""created"" true((?:, in request order)?)$")]
    public async Task ThenTheResponseHasJobs(int status, int count, string inOrder)
    {
        ThenTheResponseIs(status);
        var jobs = _body!["jobs"]!.AsArray();
        jobs.Count.ShouldBe(count);
        jobs.ShouldAllBe(j => j!["created"]!.GetValue<bool>());
        if (inOrder.Length > 0)
        {
            var names = new List<string>();
            foreach (var job in jobs)
            {
                names.Add((await (await HostSchedulerAsync()).GetJobAsync(JobId.Parse(job!["id"]!.GetValue<string>(), CultureInfo.InvariantCulture))).ShouldNotBeNull().JobName);
            }

            names.ShouldBe(["import-order", "import-order", "send-report"]);
        }
    }

    [Then(@"^the response is HTTP (\d+) and the problem has the code ""([^""]+)"" and a detail starting with ""([^""]+)""$")]
    public void ThenTheProblemHasADetailStartingWith(int status, string code, string start)
    {
        ThenTheResponseIsAndTheProblemHas(status, code);
        _body!["detail"]!.GetValue<string>().ShouldStartWith(start);
    }

    [Then(@"^the first job has the id of the job enqueued with ""([^""]+)"" and ""created"" false$")]
    public void ThenTheFirstJobHasTheExistingId(string key)
    {
        var first = _body!["jobs"]![0]!;
        (first["id"]!.GetValue<string>(), first["created"]!.GetValue<bool>()).ShouldBe((_keyedJobId.ShouldNotBeNull().ToString(), false), key);
    }

    [Then(@"^the second job has ""created"" true$")]
    public void ThenTheSecondJobIsCreated() => _body!["jobs"]![1]!["created"]!.GetValue<bool>().ShouldBeTrue();

    [Then(@"^both responses are HTTP (\d+)$")]
    public void ThenBothResponsesAre(int status) => _statuses.ShouldBe([status, status]);

    [Then(@"^the audit log has (\d+) entries with the actor ""([^""]+)"", the source ""([^""]+)"" and the action ""([^""]+)"", each listing (\d+) job ids$")]
    public async Task ThenTheAuditLogHasEntries(int count, string actor, string source, string action, int ids)
    {
        var entries = (await ReplaySteps.StorageOf(context).QueryAuditAsync(new AuditQuery { Source = source, Action = action })).Items;
        entries.Count.ShouldBe(count);
        foreach (var entry in entries)
        {
            (entry.Actor, entry.Succeeded).ShouldBe((actor, true));
            var listed = JsonNode.Parse(entry.Result!)!["jobs"]!.AsArray().Select(j => j!["id"]!.GetValue<string>()).ToList();
            listed.Count.ShouldBe(ids);
            listed.Distinct(StringComparer.Ordinal).Count().ShouldBe(ids);
        }
    }

    [Then(@"^the document has the operation ""([^""]+)"" on POST ""([^""]+)""$")]
    public void ThenTheDocumentHasTheOperation(string operationId, string path)
    {
        ThenTheResponseIs(200);
        Operations().ShouldContain(("post", path, operationId));
    }

    // ------------------------------------------------------------ client mode

    [When(@"^it calls EnqueueManyAsync with (\d+) jobs ""([^""]+)""$")]
    public async Task WhenTheClientEnqueuesMany(int count, string name)
    {
        var server = (await context.EnsureMcpHostAsync()).GetTestServer();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(context.Clock);
        services.AddCronlynClient(cronlyn => cronlyn.UseApi(new Uri(server.BaseAddress, context.ApiPattern), api =>
        {
            api.ApiKey = context.ApiKeyValues[_batchClientKey!];
            api.HttpClient = _ => new HttpClient(new RecordingHandler(_clientRequests) { InnerHandler = server.CreateHandler() }) { BaseAddress = server.BaseAddress };
        }));
        await using var client = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        using var scope = client.CreateScope();
        _batchIds = await scope.ServiceProvider.GetRequiredService<IJobScheduler>().EnqueueManyAsync([.. Enumerable.Range(0, count).Select(_ => new JobRequest(name))]);
    }

    [Then(@"^the API received exactly (\d+) request, POST ""([^""]+)""$")]
    public void ThenTheApiReceivedOneRequest(int count, string path)
    {
        _clientRequests.Count.ShouldBe(count);
        _clientRequests[0].ShouldBe(("POST", path));
    }

    // ------------------------------------------------------------ helpers

    /// <summary>The API host's scheduler: it stores jobs in the scenario's storage and runs none, so their states stay as stored.</summary>
    private async Task<IJobScheduler> HostSchedulerAsync()
        => (await context.EnsureMcpHostAsync()).Services.CreateScope().ServiceProvider.GetRequiredService<IJobScheduler>();

    private async Task<IReadOnlyList<JobExecution>> StoredAsync()
        => (await ReplaySteps.StorageOf(context).QueryJobsAsync(new JobQuery { Limit = 500 })).Items;

    private static JsonElement OrderPayload(int orderId) => JsonElement.Parse($$"""{"orderId": {{orderId}}}""");

    /// <summary>Records the method and path of every request the client application sends.</summary>
    private sealed class RecordingHandler(List<(string Method, string Path)> requests) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath));
            return base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary>The payload of <c>import-order</c>: an integer order id, so a string is refused.</summary>
public sealed class ImportOrder
{
    /// <summary>The order to import.</summary>
    [JsonPropertyName("orderId")]
    public required int OrderId { get; init; }
}

/// <summary>A job that takes <see cref="ImportOrder"/>.</summary>
public sealed class ImportOrderJob : IJob<ImportOrder>
{
    /// <inheritdoc />
    public Task ExecuteAsync(ImportOrder payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>A job that takes no payload.</summary>
public sealed class RebuildIndexJob : IJob
{
    /// <inheritdoc />
    public Task ExecuteAsync(JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}
