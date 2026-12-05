using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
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
    private readonly List<JsonNode> _recurring = [];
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
    [When(@"^(?:a client|the agent|the same caller) sends (GET|POST|PUT|PATCH|DELETE) ""([^""]+)""((?: for ""[^""]+"")?)((?: with the key ""[^""]+"")?)((?:(?: and)? with the body .+| and the body .+| as a form)?)$")]
    public async Task WhenAClientSends(string method, string path, string forPart, string keyPart, string bodyPart)
    {
        if (forPart.Length > 0)
        {
            var job = (await context.FindLatestJobAsync(forPart.Split('"')[1])).ShouldNotBeNull();
            context.LastJobId = job.Id;
            path = path.Replace("{id}", job.Id.ToString(), StringComparison.Ordinal);
        }

        if (path.Contains("/recurring-jobs", StringComparison.Ordinal))
        {
            await context.EnsureStartedAsync(); // the nodes seed declared recurring jobs and run the Givens that add them at runtime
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
            case CronlynErrorCodes.RecurringConflict: // the name runs another job type
                context.EnsureJobRegistered("send-reminder");
                context.EnsureJobRegistered("generate-report");
                await context.SharedInMemoryStorage.StoreRecurringJobAsync("customer-42", "send-reminder", new RecurringSchedule { Cron = "0 6 * * *" }, RecurringJobSource.Runtime, now);
                await SendAsync("PUT", api + "/recurring-jobs/customer-42", null, """{"jobName":"generate-report","schedule":{"cron":"0 6 * * *"}}""");
                break;
            case CronlynErrorCodes.RecurringDeclared: // declared in code: the next start would bring it back
                context.EnsureJobRegistered("nightly-report");
                await context.SharedInMemoryStorage.StoreRecurringJobAsync("nightly-report", "0 2 * * *", now);
                await SendAsync("DELETE", api + "/recurring-jobs/nightly-report", null, null);
                break;
            case CronlynErrorCodes.ScheduleInvalid: // a cron and an interval
                context.EnsureJobRegistered("send-reminder");
                await SendAsync("PUT", api + "/recurring-jobs/reminder-42", null, """{"jobName":"send-reminder","schedule":{"cron":"0 9 * * *","interval":"00:45:00"}}""");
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

    [GeneratedRegex(@"^\| `(GET|POST|PUT|PATCH|DELETE) (/v1/\S+)` \| `([a-z_]+)` \|")]
    private static partial Regex RouteRow();

    // ------------------------------------------------------------ recurring jobs

    [Then(@"^the response is HTTP (\d+) with the change ""([^""]+)""$")]
    public void ThenTheResponseIsWithTheChange(int status, string change)
    {
        ThenTheResponseIs(status);
        _body!["change"]!.GetValue<string>().ShouldBe(change);
    }

    [Then(@"^the recurring job ""([^""]+)"" is stored for ""([^""]+)"" with the schedule (\{.*\}) and the payload (\{.*\})$")]
    public async Task ThenTheRecurringJobIsStored(string name, string jobName, string schedule, string payload)
    {
        var job = (await ReplaySteps.StorageOf(context).GetRecurringJobAsync(name)).ShouldNotBeNull();
        (job.JobName, job.Source).ShouldBe((jobName, RecurringJobSource.Runtime));
        job.Schedule.ShouldBe(Engine.ScheduleMath.FromJson(schedule));
        JsonNode.DeepEquals(JsonNode.Parse(job.Payload!), JsonNode.Parse(payload)).ShouldBeTrue(job.Payload);
    }

    [Then(@"^the response lists the recurring jobs ""([^""]+)"" and ""([^""]+)"", and a next cursor$")]
    public void ThenTheResponseListsTheRecurringJobs(string first, string second)
    {
        ThenTheResponseIs(200);
        _body!["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).ShouldBe([first, second]);
        _body["nextCursor"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
    }

    [When(@"^the client follows the cursor to the last page of recurring jobs$")]
    public async Task WhenTheClientFollowsTheCursorOfRecurringJobs()
    {
        var path = _request.Path;
        _recurring.AddRange(_body!["items"]!.AsArray().Select(i => i!));
        while (_body!["nextCursor"]?.GetValue<string>() is { } cursor)
        {
            await SendAsync("GET", $"{path}&cursor={Uri.EscapeDataString(cursor)}", null, null);
            ThenTheResponseIs(200);
            _recurring.AddRange(_body!["items"]!.AsArray().Select(i => i!));
        }
    }

    [Then(@"^it has read these recurring jobs once each, in this order:$")]
    public void ThenItHasReadTheseRecurringJobs(DataTable table)
    {
        _recurring.Count.ShouldBe(table.Rows.Count);
        foreach (var (row, item) in table.Rows.Zip(_recurring))
        {
            item["name"]!.GetValue<string>().ShouldBe(row["name"]);
            item["jobName"]!.GetValue<string>().ShouldBe(row["job"]);
            Engine.ScheduleMath.FromJson(item["schedule"]!.ToJsonString()).ShouldBe(Engine.ScheduleMath.FromJson(row["schedule"]));
            item["source"]!.GetValue<string>().ShouldBe(row["source"]);
            item["nextDueAt"]!.GetValue<DateTimeOffset>().ShouldBe(CronlynTestContext.ParseTime(row["next due"]));
        }
    }

    [Then(@"^the response is the recurring job ""([^""]+)"" of ""([^""]+)"" with the cron ""([^""]+)"", the source ""([^""]+)"", next due at (\S+), paused with the reason ""([^""]+)""$")]
    public void ThenTheResponseIsTheRecurringJob(string name, string jobName, string cron, string source, string next, string reason)
    {
        (_body!["name"]!.GetValue<string>(), _body["jobName"]!.GetValue<string>(), _body["schedule"]!["cron"]!.GetValue<string>(), _body["source"]!.GetValue<string>())
            .ShouldBe((name, jobName, cron, source));
        _body["nextDueAt"]!.GetValue<DateTimeOffset>().ShouldBe(CronlynTestContext.ParseTime(next));
        (_body["isPaused"]!.GetValue<bool>(), _body["pauseReason"]!.GetValue<string>()).ShouldBe((true, reason));
    }

    [Then(@"^the recurring job ""([^""]+)"" is paused with the reason ""([^""]+)"" and ""([^""]+)"" is not paused$")]
    public async Task ThenOneIsPausedAndTheOtherNot(string paused, string reason, string other)
    {
        var storage = ReplaySteps.StorageOf(context);
        var job = (await storage.GetRecurringJobAsync(paused)).ShouldNotBeNull();
        (job.IsPaused, job.PauseReason).ShouldBe((true, reason));
        (await storage.GetRecurringJobAsync(other)).ShouldNotBeNull().IsPaused.ShouldBeFalse();
    }

    [Then(@"^the recurring jobs ""([^""]+)"" and ""([^""]+)"" are not paused$")]
    public async Task ThenTheRecurringJobsAreNotPaused(string first, string second)
    {
        var storage = ReplaySteps.StorageOf(context);
        foreach (var name in (string[])[first, second])
        {
            var job = (await storage.GetRecurringJobAsync(name)).ShouldNotBeNull();
            (job.IsPaused, job.PauseReason).ShouldBe((false, null));
        }
    }

    [Then(@"^the response lists the next occurrences (.+)$")]
    public void ThenTheResponseListsTheNextOccurrences(string list)
        => _body!["nextOccurrences"]!.AsArray().Select(o => o!.GetValue<DateTimeOffset>()).ShouldBe(Core.RecurringJobSteps.ParseList(list));

    // ------------------------------------------------------------ remote client (UseApi)

    [When(@"^the client adds the recurring job ""([^""]+)"" for ""([^""]+)"" with cron ""([^""]+)""((?: and the payload \{.*\})?) with IJobScheduler$")]
    public async Task WhenTheClientAddsTheRecurringJob(string name, string jobName, string cron, string payloadPart)
    {
        await context.EnsureStartedAsync(); // the Givens that add recurring jobs at runtime
        var scheduler = await ClientSchedulerAsync();
        JsonElement? payload = payloadPart.Length == 0 ? null : JsonElement.Parse(payloadPart[payloadPart.IndexOf('{', StringComparison.Ordinal)..]);
        try
        {
            context.LastResult = await scheduler.AddOrUpdateRecurringAsync(name, jobName, new RecurringSchedule { Cron = cron }, payload);
        }
        catch (CronlynException e)
        {
            context.LastException = e;
        }
    }

    [When(@"^the client reads the throughput of the last hour with IJobScheduler$")]
    public async Task WhenTheClientReadsTheThroughput()
    {
        var scheduler = await ClientSchedulerAsync();
        try
        {
            context.LastResult = await scheduler.GetThroughputAsync(ThroughputRange.LastHour);
        }
        catch (NotSupportedException e)
        {
            context.LastException = e;
        }
    }

    [Then(@"^it throws a NotSupportedException with the message ""(.+)""$")]
    public void ThenItThrowsNotSupported(string message) => context.LastException.ShouldBeOfType<NotSupportedException>().Message.ShouldBe(message);

    [When(@"^the client removes the recurring job ""([^""]+)"" with IJobScheduler$")]
    public async Task WhenTheClientRemoves(string name)
        => context.LastResult = await (await ClientSchedulerAsync()).RemoveRecurringAsync(name);

    [Then(@"^the client is told ""([^""]+)""$")]
    public void ThenTheClientIsToldTheChange(string change) => context.ResultAs<RecurringJobChange>().ShouldBe(Enum.Parse<RecurringJobChange>(change));

    [Then(@"^the client is told (true|false)$")]
    public void ThenTheClientIsTold(bool removed) => context.ResultAs<bool>().ShouldBe(removed);

    [Then(@"^the client reads the recurring job ""([^""]+)"" of ""([^""]+)"" with the cron ""([^""]+)"", next due at (\S+) and the payload (\{.*\})$")]
    public async Task ThenTheClientReadsTheRecurringJob(string name, string jobName, string cron, string next, string payload)
    {
        var job = (await (await ClientSchedulerAsync()).GetRecurringJobAsync(name)).ShouldNotBeNull();
        (job.Name, job.JobName, job.Schedule, job.Source, job.NextDueAt).ShouldBe(
            (name, jobName, new RecurringSchedule { Cron = cron }, RecurringJobSource.Runtime, CronlynTestContext.ParseTime(next)));
        JsonNode.DeepEquals(JsonNode.Parse(job.Payload!), JsonNode.Parse(payload)).ShouldBeTrue(job.Payload);
    }

    [Then(@"^the client reads no recurring job ""([^""]+)""$")]
    public async Task ThenTheClientReadsNoRecurringJob(string name) => (await (await ClientSchedulerAsync()).GetRecurringJobAsync(name)).ShouldBeNull();

    [Then(@"^the client lists the recurring jobs of ""([^""]+)"" and finds ""([^""]+)"" only$")]
    public async Task ThenTheClientListsTheRecurringJobs(string jobName, string name)
    {
        var page = await (await ClientSchedulerAsync()).QueryRecurringJobsAsync(jobName);
        (page.Items.ShouldHaveSingleItem().Name, page.NextCursor).ShouldBe((name, null));
    }

    [Then(@"^the client previews the next (\d+) occurrences of ""([^""]+)"": (.+)$")]
    public async Task ThenTheClientPreviews(int count, string name, string list)
        => (await (await ClientSchedulerAsync()).GetNextOccurrencesAsync(name, count)).ShouldBe(Core.RecurringJobSteps.ParseList(list));

    [Then(@"^the client previews the cron ""([^""]+)"" for ""([^""]+)"": (.+)$")]
    public async Task ThenTheClientPreviewsTheCron(string cron, string name, string list)
    {
        var expected = Core.RecurringJobSteps.ParseList(list);
        var scheduler = await ClientSchedulerAsync();
        var jobName = (await scheduler.GetRecurringJobAsync(name)).ShouldNotBeNull().JobName;
        (await scheduler.GetNextOccurrencesAsync(name, jobName, new RecurringSchedule { Cron = cron }, expected.Count)).ShouldBe(expected);
    }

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

