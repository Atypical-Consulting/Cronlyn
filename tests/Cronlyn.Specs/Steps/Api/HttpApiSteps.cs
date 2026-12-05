using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cronlyn.Api;
using Cronlyn.Specs.Steps.Docs;
using Cronlyn.Specs.Steps.Shared;
using Cronlyn.Storage;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Api;

/// <summary>HttpApi.feature: the HTTP API, mapped in the same in-process host as the MCP endpoint, and the remote client of <c>UseApi</c>.</summary>
[Binding]
public sealed partial class HttpApiSteps(CronlynTestContext context, OpsState ops) : IAsyncDisposable
{
    private const string ClientKey = "client";

    private HttpResponseMessage? _response;
    private JsonNode? _body;
    private (string Method, string Path, string? Key, string? Body) _request;
    private readonly List<string> _read = [];
    private ServiceProvider? _client;

    // ------------------------------------------------------------ requests

    [Given(@"^the HTTP API is mapped at ""([^""]+)""$")]
    public void GivenTheApiIsMappedAt(string path) => context.ApiPattern = path;

    [When(@"^a client sends GET ""([^""]+)"" without valid credentials$")]
    public async Task WhenAClientSendsWithoutCredentials(string path)
    {
        using var http = await context.CreateMcpHttpClientAsync(token: null);
        await ReadAsync(await http.GetAsync(new Uri(path, UriKind.Relative)));
    }

    // Optional parts are captured as a whole, because Reqnroll drops unmatched groups.
    [When(@"^(?:a client|the agent|the same caller) sends (GET|POST|PATCH|DELETE) ""([^""]+)""((?: for ""[^""]+"")?)((?: with the key ""[^""]+"")?)((?:(?: and)? with the body .+| and the body .+| as a form)?)$")]
    public async Task WhenAClientSends(string method, string path, string forPart, string keyPart, string bodyPart)
    {
        if (forPart.Length > 0)
        {
            var job = (await context.FindLatestJobAsync(forPart.Split('"')[1])).ShouldNotBeNull();
            context.LastJobId = job.Id;
            path = path.Replace("{id}", job.Id.ToString(), StringComparison.Ordinal);
        }

        var key = keyPart.Length == 0 ? null : keyPart.Split('"')[1];
        if (bodyPart.EndsWith("as a form", StringComparison.Ordinal))
        {
            using var http = await ClientAsync(key);
            using var form = new FormUrlEncodedContent([]);
            await ReadAsync(await http.PostAsync(new Uri(path, UriKind.Relative), form));
            return;
        }

        var body = bodyPart.Length == 0 ? null : bodyPart[(bodyPart.IndexOf("body ", StringComparison.Ordinal) + 5)..];
        _request = (method, path, key, body);
        if (path.Contains("?wait=", StringComparison.Ordinal))
        {
            await context.EnsureMcpHostAsync(); // started before the wait, so the clock does not move while the host starts
            var id = context.LastJobId!.Value;
            await OpsSteps.WaitAsync(context, ops, TimeSpan.FromSeconds(60), async () =>
            {
                await SendAsync(method, path, key, body);
                _response!.StatusCode.ShouldBe(HttpStatusCode.OK);
                var job = (await context.JobStorage.GetJobAsync(id)).ShouldNotBeNull();
                _body!["state"]!.GetValue<string>().ShouldBe(job.State.ToString());
                return job;
            }, context.McpClock);
            return;
        }

        await SendAsync(method, path, key, body);
    }

    [When(@"^a client causes the error ""([^""]+)"" through the HTTP API$")]
    public async Task WhenAClientCausesTheError(string code)
    {
        var api = context.ApiPattern + "/v1";
        var now = context.Clock.GetUtcNow();
        switch (code)
        {
            case CronlynErrorCodes.InvalidRequest:
                await SendAsync("POST", api + "/jobs/cancel", null, """{"jobNmae":"send-newsletter"}""");
                break;
            case CronlynErrorCodes.BackfillRange:
                context.RegisterJob("hourly-sync", job => job.RunOn("0 * * * *"));
                await context.EnsureStartedAsync();
                if (await context.JobStorage.GetRecurringJobAsync("hourly-sync") is null)
                {
                    await context.JobStorage.StoreRecurringJobAsync("hourly-sync", "0 * * * *", now);
                }

                await SendAsync("POST", api + "/recurring-jobs/hourly-sync/backfill", null, $$"""{"from":"{{Iso(now.AddHours(-1))}}","to":"{{Iso(now.AddHours(1))}}"}""");
                break;
            case CronlynErrorCodes.Forbidden: // the agent has jobs:write, not jobs:delete
                await SendAsync("DELETE", $"{api}/jobs/{JobId.New(context.Clock)}", null, null);
                break;
            case CronlynErrorCodes.JobNotExposed:
                context.RegisterJob("charge-order");
                context.McpExposedJobs = [];
                await SendAsync("POST", api + "/jobs", null, """{"jobName":"charge-order"}""");
                break;
            case CronlynErrorCodes.NotFound:
                await SendAsync("GET", $"{api}/jobs/{JobId.New(context.Clock)}", null, null);
                break;
            case CronlynErrorCodes.JobState: // only a finished job runs again
                var id = await ReplaySteps.StoreHeldAsync(context, "sync-invoices");
                await SendAsync("POST", $"{api}/jobs/{id}/retry", null, "{}");
                break;
            case CronlynErrorCodes.ApprovalInvalid:
                await SendAsync("POST", api + "/queues/emails/pause", null, """{"approvalRequestId":999}""");
                break;
            case CronlynErrorCodes.RateLimited:
                context.McpConfiguration.Add(s => s.MaxChangesPerMinute = 1);
                await SendAsync("POST", api + "/queues/emails/pause", null, "{}");
                _response!.StatusCode.ShouldBe(HttpStatusCode.OK);
                await SendAsync("POST", api + "/queues/emails/pause", null, "{}");
                break;
            default:
                throw new InvalidOperationException($"No way to cause {code} in this step.");
        }
    }

    [When(@"^the client follows the cursor to the last page$")]
    public async Task WhenTheClientFollowsTheCursor()
    {
        var path = _request.Path;
        _read.AddRange(Items());
        while (_body!["nextCursor"]?.GetValue<string>() is { } cursor)
        {
            await SendAsync("GET", $"{path}&cursor={Uri.EscapeDataString(cursor)}", null, null);
            _response!.StatusCode.ShouldBe(HttpStatusCode.OK);
            _read.AddRange(Items());
        }
    }

    [When(@"^a user approves the request and the agent sends the same request with the approval request id$")]
    public async Task WhenAUserApprovesAndTheAgentResends()
    {
        var id = _body!["approvalRequestId"]!.GetValue<long>();
        var approver = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "lead"), new Claim(ClaimTypes.Role, ApprovalService.DefaultApproverRole)], "test"));
        (await ApprovalService.Create(context.FirstNode.Services).ApproveAsync(id, approver)).State.ShouldBe(ApprovalState.Approved);
        var (method, path, key, body) = _request;
        if (body is null)
        {
            // DELETE takes it in the query; a route with a body, in the body.
            await SendAsync(method, $"{path}{(path.Contains('?', StringComparison.Ordinal) ? '&' : '?')}approvalRequestId={id}", key, null);
            return;
        }

        var json = JsonNode.Parse(body)!.AsObject();
        json["approvalRequestId"] = id;
        await SendAsync(method, path, key, json.ToJsonString());
    }

    // ------------------------------------------------------------ responses

    [Then(@"^the response is HTTP (\d+)$")]
    public void ThenTheResponseIs(int status) => Status().ShouldBe(status, _body?.ToJsonString());

    [Then(@"^the response is HTTP (\d+) with the content type ""([^""]+)""$")]
    public void ThenTheResponseIsWithTheContentType(int status, string type)
    {
        ThenTheResponseIs(status);
        _response!.Content.Headers.ContentType!.MediaType.ShouldBe(type);
    }

    [Then(@"^the response is HTTP (\d+) and the problem has the code ""([^""]+)""$")]
    public void ThenTheResponseIsAndTheProblemHas(int status, string code)
    {
        ThenTheResponseIsWithTheContentType(status, "application/problem+json");
        ThenTheProblemHasTheCode(code);
    }

    [Then(@"^the problem has the code ""([^""]+)""$")]
    public void ThenTheProblemHasTheCode(string code)
    {
        _body!["code"]!.GetValue<string>().ShouldBe(code);
        _body["status"]!.GetValue<int>().ShouldBe(Status());
        _body["detail"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        _body["fix"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
    }

    [Then(@"^the problem has the code ""([^""]+)"", the type ""([^""]+)"" and a fix naming ""([^""]+)""$")]
    public void ThenTheProblemHasTheCodeTypeAndFix(string code, string type, string named)
    {
        ThenTheProblemHasTheCode(code);
        _body!["type"]!.GetValue<string>().ShouldBe(type);
        _body["fix"]!.GetValue<string>().ShouldContain(named);
    }

    [Then(@"^the response is HTTP (\d+) with a ""Retry-After"" header of (\d+) seconds$")]
    public void ThenTheResponseHasRetryAfter(int status, int seconds)
    {
        ThenTheResponseIs(status);
        _response!.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(seconds));
    }

    [Then(@"^the response is HTTP 202 with an approval request id$")]
    public async Task ThenTheResponseIsHeldForApproval()
    {
        ThenTheResponseIs(202);
        var id = _body!["approvalRequestId"]!.GetValue<long>();
        var approval = (await ApprovalService.Create((await context.EnsureStartedAsync()).Services).GetAsync(id)).ShouldNotBeNull();
        (approval.Source, approval.State, approval.RequestedBy).ShouldBe(("api", ApprovalState.Pending, CronlynTestContext.McpAgentName));
    }

    [Given(@"^""([^""]+)"" has an execution$")]
    public async Task GivenHasAnExecution(string name)
    {
        if (await context.FindLatestJobAsync(name) is null)
        {
            await context.EnqueueAsync(name);
            await context.WaitUntilIdleAsync();
        }

        context.LastJobId = (await context.FindLatestJobAsync(name)).ShouldNotBeNull().Id;
    }

    [Then(@"^the execution is still stored$")]
    public async Task ThenTheExecutionIsStillStored()
        => (await ReplaySteps.StorageOf(context).GetJobAsync(context.LastJobId!.Value)).ShouldNotBeNull();

    [Then(@"^the response lists the (\d+) jobs that would be cancelled and no next cursor$")]
    public async Task ThenTheResponseListsTheJobsThatWouldBeCancelled(int count)
    {
        ThenTheResponseIs(200);
        _body!["dryRun"]!.GetValue<bool>().ShouldBeTrue();
        _body["nextCursor"].ShouldBeNull();
        var expected = (await ReplaySteps.StorageOf(context).QueryJobsAsync(new JobQuery { JobName = "send-newsletter", Limit = 500 })).Items.Select(j => j.Id.ToString());
        _body["jobIds"]!.AsArray().Select(i => i!.GetValue<string>()).ShouldBe(expected, ignoreOrder: true);
        _body["jobIds"]!.AsArray().Count.ShouldBe(count);
    }

    [Then(@"^the response has (\d+) items and a next cursor$")]
    public void ThenTheResponseHasItemsAndANextCursor(int count)
    {
        ThenTheResponseIs(200);
        Items().Count.ShouldBe(count);
        _body!["nextCursor"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
    }

    [Then(@"^it has read the (\d+) executions once each, newest first$")]
    public async Task ThenItHasReadTheExecutionsOnceEach(int count)
    {
        var stored = (await ReplaySteps.StorageOf(context).QueryJobsAsync(new JobQuery { JobName = "import-catalog", Limit = 500 })).Items;
        stored.Count.ShouldBe(count);
        _read.ShouldBe([.. stored.OrderByDescending(j => j.CreatedAt).Select(j => j.Id.ToString())]);
    }

    [Then(@"^the audit log records the actor ""([^""]+)"", the source ""([^""]+)"" and the action ""([^""]+)""$")]
    public async Task ThenTheAuditLogRecords(string actor, string source, string action)
    {
        var entry = (await ReplaySteps.StorageOf(context).QueryAuditAsync(new AuditQuery { Source = source, Action = action })).Items.ShouldHaveSingleItem();
        (entry.Actor, entry.Succeeded).ShouldBe((actor, true));
    }

    [Then(@"^the refusal is recorded in the audit log$")]
    public async Task ThenTheRefusalIsRecorded()
    {
        var refusal = (await ReplaySteps.StorageOf(context).QueryAuditAsync(new AuditQuery { Source = "api" })).Items.Where(e => !e.Succeeded).ShouldHaveSingleItem();
        refusal.Actor.ShouldStartWith("api-key:");
        refusal.Target.ShouldBe(context.LastJobId.ToString());
        refusal.Result!.ShouldContain(_body!["code"]!.GetValue<string>());
    }

    // ------------------------------------------------------------ OpenAPI

    [Then(@"^the document lists every route of the API with its operation id$")]
    public async Task ThenTheDocumentListsEveryRoute()
    {
        if (_response is null)
        {
            await ReadAsync(context.ResultAs<HttpResponseMessage>()); // sent by "an authenticated client sends GET"
        }

        ThenTheResponseIs(200);
        var documented = File.ReadLines(Path.Combine(Dotnet.RepositoryRoot, "docs", "api.md"))
            .Select(line => RouteRow().Match(line))
            .Where(m => m.Success)
            .Select(m => (Method: m.Groups[1].Value.ToLowerInvariant(), Path: m.Groups[2].Value, OperationId: m.Groups[3].Value))
            .ToList();
        documented.Count.ShouldBeGreaterThan(20, "docs/api.md lists the routes in a table");
        Operations().ShouldBe(documented, ignoreOrder: true);
    }

    [Then(@"^every operation id is unique$")]
    public void ThenEveryOperationIdIsUnique()
    {
        var ids = Operations().Select(o => o.OperationId).ToList();
        ids.Distinct(StringComparer.Ordinal).Count().ShouldBe(ids.Count);
    }

    [Then(@"^the operation ids include (.+)$")]
    public void ThenTheOperationIdsInclude(string list)
    {
        var ids = Operations().Select(o => o.OperationId).ToList();
        foreach (Match quoted in Quoted().Matches(list))
        {
            ids.ShouldContain(quoted.Groups[1].Value);
        }
    }

    [GeneratedRegex("\"([^\"]+)\"")]
    private static partial Regex Quoted();

    /// <summary>The document's operations, its <c>/openapi.json</c> route included (it has no operation id).</summary>
    private List<(string Method, string Path, string OperationId)> Operations()
        => [.. _body!["paths"]!.AsObject().SelectMany(path => path.Value!.AsObject()
            .Where(operation => operation.Value?["operationId"] is not null)
            .Select(operation => (operation.Key, "/v1" + path.Key, operation.Value!["operationId"]!.GetValue<string>())))];

    [GeneratedRegex(@"^\| `(GET|POST|PATCH|DELETE) (/v1/\S+)` \| `([a-z_]+)` \|")]
    private static partial Regex RouteRow();

    // ------------------------------------------------------------ remote client (UseApi)

    [Given(@"^a worker application with the HTTP API, exposing ""([^""]+)""$")]
    public void GivenAWorkerExposing(string name)
    {
        context.RegisterJob(name);
        context.McpExposedJobs = [name];
    }

    [Given(@"^a client application configured with AddCronlynClient and UseApi, holding an API key with ""([^""]+)""$")]
    public void GivenAClientApplicationWithAKey(string permissions)
    {
        if (context.ApiKeyValues.Count == 0)
        {
            context.McpDefaultPermissions = true;
            context.ConfigureSecurity(s => s.AddApiKeys(context.ApiKeys.Root));
        }

        var key = context.ApiKeyValues[ClientKey] = CronlynApiKeys.NewKey();
        context.ApiKeys.Add(ClientKey, CronlynApiKeys.Hash(key), permissions);
    }

    [When(@"^the client enqueues ""([^""]+)"" with IJobScheduler$")]
    public async Task WhenTheClientEnqueues(string name)
        => context.LastJobId = await (await ClientSchedulerAsync()).EnqueueAsync(name);

    [When(@"^the client enqueues ""([^""]+)"" tagged ""([^""]+)"" = ""([^""]+)"" with IJobScheduler$")]
    public async Task WhenTheClientEnqueuesTagged(string name, string key, string value)
        => context.LastJobId = await (await ClientSchedulerAsync()).EnqueueAsync(
            name, options: new EnqueueOptions { Tags = new Dictionary<string, string>(StringComparer.Ordinal) { [key] = value } });

    [When(@"^the client queries the jobs tagged ""([^""]+)"" = ""([^""]+)"" with IJobScheduler$")]
    public async Task WhenTheClientQueriesByTag(string key, string value)
        => context.LastResult = await (await ClientSchedulerAsync()).QueryJobsAsync(
            new JobFilter { Tags = new Dictionary<string, string>(StringComparer.Ordinal) { [key] = value } });

    [Then(@"^the client finds that job only, tagged ""([^""]+)"" = ""([^""]+)""$")]
    public void ThenTheClientFindsThatJob(string key, string value)
    {
        var job = context.ResultAs<Page<JobExecution>>().Items.ShouldHaveSingleItem();
        job.Id.ShouldBe(context.LastJobId!.Value);
        job.Tags.ShouldContainKeyAndValue(key, value);
    }

    [When(@"^the client enqueues ""([^""]+)"", which the server does not expose$")]
    public async Task WhenTheClientEnqueuesANotExposedJob(string name)
    {
        context.RegisterJob(name);
        context.McpExposedJobs = [];
        var scheduler = await ClientSchedulerAsync();
        context.LastException = await Should.ThrowAsync<CronlynException>(() => scheduler.EnqueueAsync(name));
    }

    [When(@"^the client retries ""([^""]+)"" with IJobScheduler$")]
    public async Task WhenTheClientRetries(string name)
    {
        var job = (await context.FindLatestJobAsync(name)).ShouldNotBeNull();
        var scheduler = await ClientSchedulerAsync();
        context.LastException = await Should.ThrowAsync<CronlynException>(() => scheduler.RetryAsync(job.Id));
    }

    [Then(@"^a CronlynException is thrown with code ""([^""]+)"" and the approval request id$")]
    public async Task ThenACronlynExceptionWithTheApprovalRequestId(string code)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        var approval = (await ApprovalService.Create(context.FirstNode.Services).GetAsync(exception.ApprovalRequestId.ShouldNotBeNull())).ShouldNotBeNull();
        (approval.Source, approval.State, approval.RequestedBy).ShouldBe(("api", ApprovalState.Pending, "api-key:" + ClientKey));
    }

    [Then(@"^the worker runs the job$")]
    public async Task ThenTheWorkerRunsTheJob()
    {
        await context.EnsureStartedAsync();
        await context.WaitUntilIdleAsync();
        ((await context.JobStorage.GetJobAsync(context.LastJobId!.Value))?.State).ShouldBe(JobState.Succeeded);
    }

    [Then(@"^the client has no storage configured$")]
    public void ThenTheClientHasNoStorage() => _client.ShouldNotBeNull().GetService<IJobStorage>().ShouldBeNull();

    [Then(@"^the audit log records the client's key as the actor$")]
    public Task ThenTheAuditLogRecordsTheClientsKey() => ThenTheAuditLogRecords("api-key:" + ClientKey, "api", "schedule_job");

    /// <summary>The client application's <see cref="IJobScheduler"/>: <c>AddCronlynClient</c> with <c>UseApi</c>, over the host's test server.</summary>
    private async Task<IJobScheduler> ClientSchedulerAsync()
    {
        if (_client is null)
        {
            var server = (await context.EnsureMcpHostAsync()).GetTestServer();
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(context.Clock);
            services.AddCronlynClient(cronlyn => cronlyn.UseApi(new Uri(server.BaseAddress, context.ApiPattern), api =>
            {
                api.ApiKey = context.ApiKeyValues[ClientKey];
                api.HttpClient = _ => server.CreateClient();
            }));
            _client = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        }

        return _client.CreateScope().ServiceProvider.GetRequiredService<IJobScheduler>();
    }

    public async ValueTask DisposeAsync()
    {
        _response?.Dispose();
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------ HTTP

    /// <summary>A client of the host: with the API key <paramref name="key"/>, or else as the test agent.</summary>
    private async Task<HttpClient> ClientAsync(string? key)
    {
        if (key is null)
        {
            return await context.CreateMcpHttpClientAsync();
        }

        var http = await context.CreateMcpHttpClientAsync(token: null);
        http.DefaultRequestHeaders.Add(CronlynApiKeys.Header, context.ApiKeyValues[key]);
        return http;
    }

    private async Task SendAsync(string method, string path, string? key, string? body)
    {
        using var http = await ClientAsync(key);
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        await ReadAsync(await http.SendAsync(request));
    }

    private async Task ReadAsync(HttpResponseMessage response)
    {
        _response?.Dispose();
        _response = response;
        context.LastResult = response;
        var text = await response.Content.ReadAsStringAsync();
        _body = text.Length > 0 && response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.Ordinal) == true ? JsonNode.Parse(text) : null;
        if (_body is JsonObject { } answer && answer["jobId"] is JsonValue jobId && jobId.TryGetValue<string>(out var id))
        {
            context.LastJobId = JobId.Parse(id, CultureInfo.InvariantCulture); // the job a schedule_job request created
        }
    }

    private int Status() => (int)_response.ShouldNotBeNull().StatusCode;

    private List<string> Items() => [.. _body!["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>())];

    private static string Iso(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

