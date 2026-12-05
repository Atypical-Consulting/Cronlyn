using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>Scenario state of ResultDelivery.feature (Reqnroll creates one per scenario; the nodes get it as a singleton).</summary>
public sealed class ResultDeliveryState
{
    /// <summary>The fake endpoint behind each named HTTP client, by client name.</summary>
    internal Dictionary<string, FakeHttpEndpoint> Endpoints { get; } = [];

    /// <summary>What each <see cref="ResultTestJob"/> returns, by job name.</summary>
    internal ConcurrentDictionary<string, JsonNode?> Results { get; } = new();

    /// <summary>The enqueue options (tags, tenant) of a sending job, by job name.</summary>
    internal Dictionary<string, EnqueueOptions> Enqueue { get; } = [];

    /// <summary>The clients whose endpoint never answers: the engine's timeout ends each attempt.</summary>
    internal HashSet<string> NeverAnswers { get; } = [];

    /// <summary>The fake alert webhooks, once a channel is registered.</summary>
    internal FakeAlertEndpoints? Alerts { get; set; }

    /// <summary>The webhook URL of each alert channel, by channel name.</summary>
    internal Dictionary<string, Uri> AlertUrls { get; } = [];

    /// <summary>The request a "that request" step checks.</summary>
    internal FakeRequest? Request { get; set; }

    /// <summary>The delivery job an "it carries" step checks.</summary>
    internal JobExecution? Delivery { get; set; }

    /// <summary>Every log line of a run that signs its deliveries.</summary>
    internal CapturingLoggerProvider Logs { get; } = new();

    /// <summary>The signing secret the scenario configured, kept to verify the signature.</summary>
    internal string? Secret { get; set; }
}

/// <summary>A job that runs like <see cref="TestJob"/> (recorded, throws on demand) and returns the result its scenario set for its name.</summary>
public sealed class ResultTestJob(ResultDeliveryState state, TestJobRegistry registry, TestNodeInfo node, TimeProvider time) : IJob<JsonObject?, JsonNode?>
{
    public async Task<JsonNode?> ExecuteAsync(JsonObject? payload, JobContext context, CancellationToken cancellationToken)
    {
        await new TestJob(registry, node, time).ExecuteAsync(payload, context, cancellationToken);
        return state.Results.TryGetValue(context.JobName, out var result) ? result?.DeepClone() : null;
    }
}

/// <summary>ResultDelivery.feature: a job's result posted through a named HTTP client to a fake endpoint.</summary>
[Binding]
[Scope(Feature = "Result delivery")]
public sealed class ResultDeliverySteps(CronlynTestContext context, ResultDeliveryState state, LifecycleProbe probe)
{
    [Given(@"^a named HTTP client ""([^""]+)"" with the base address ""([^""]+)""((?: and a fake endpoint)?)$")]
    public void GivenANamedHttpClient(string name, string baseAddress, string suffix)
    {
        _ = suffix; // every client gets a fake endpoint, so no request ever leaves the process
        var endpoint = new FakeHttpEndpoint(() => context.Clock);
        state.Endpoints[name] = endpoint;
        context.ServiceConfiguration.Add(services =>
        {
            services.TryAddSingleton(state);
            services.AddHttpClient(name, client => client.BaseAddress = new Uri(baseAddress))
                .ConfigurePrimaryHttpMessageHandler(() => endpoint);
        });
    }

    [Given(@"^a named HTTP client ""([^""]+)"" with no base address$")]
    public void GivenANamedHttpClientWithNoBaseAddress(string name)
    {
        var endpoint = new FakeHttpEndpoint(() => context.Clock);
        state.Endpoints[name] = endpoint;
        context.ServiceConfiguration.Add(services => services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => endpoint));
    }

    [Given(@"^the job ""([^""]+)"" sends its result to ""([^""]+)"" at ""([^""]+)""$")]
    public void GivenTheJobSendsItsResult(string job, string client, string path)
        => context.CronlynConfiguration.Add(c => c.AddJob<ResultTestJob, JsonObject?, JsonNode?>(job, j => j.SendResultTo(client, path)));

    [Given(@"^the job ""([^""]+)"" returns no result and sends its result to ""([^""]+)"" at ""([^""]+)""$")]
    public void GivenAJobWithNoResultSendsItsResult(string job, string client, string path)
        => context.RegisterJob(job, j => j.SendResultTo(client, path));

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

    [Then(@"^startup fails with ""([^""]+)"" naming the client ""([^""]+)"" and the job ""([^""]+)""$")]
    public void ThenStartupFailsNamingTheClientAndTheJob(string code, string client, string job)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The job '{job}' sends its result to the HTTP client '{client}', which has no absolute base address.");
    }

    [Then(@"^startup fails with ""([^""]+)"" saying the client ""([^""]+)"" must use HTTPS$")]
    public void ThenStartupFailsSayingTheClientMustUseHttps(string code, string client)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldStartWith($"The HTTP client '{client}' must use HTTPS");
    }

    [Then(@"^startup fails with ""([^""]+)"" saying ""([^""]+)"" returns no result to send$")]
    public void ThenStartupFailsSayingTheJobReturnsNoResult(string code, string job)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The job '{job}' returns no result to send.");
    }

    [Then(@"^startup fails with ""([^""]+)"" saying the signing secret of ""([^""]+)"" is not a Standard Webhooks secret$")]
    public void ThenStartupFailsSayingTheSigningSecretIsInvalid(string code, string job)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The signing secret of the job '{job}' is not a Standard Webhooks secret."); // names the job, never the secret
    }

    [Then(@"^startup fails with ""([^""]+)"" saying the path ""([^""]+)"" of ""([^""]+)"" is not relative$")]
    public void ThenStartupFailsSayingThePathIsNotRelative(string code, string path, string job)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The job '{job}' sends its result to the path '{path}', which is not relative to the client's base address.");
    }

    // ---------------------------------------------------------------- sending jobs and endpoints

    /// <summary>A chain has no enqueue options: an enqueue filter tags its first job and sets its tenant, which the next steps inherit.</summary>
    [Given(@"^a chain ""([^""]+)"" then ""([^""]+)"" enqueued with the tag ""([^""]+)"" ""([^""]+)"" for the tenant ""([^""]+)"", where ""\1"" sends its result to ""([^""]+)"" at ""([^""]+)""$")]
    public async Task GivenAChainThatSendsItsResult(string parent, string child, string key, string value, string tenant, string client, string path)
    {
        context.ServiceConfiguration.Add(s => s.AddSingleton(probe));
        probe.OnEnqueue = job =>
        {
            if (job.JobName == parent)
            {
                job.SetTag(key, value);
                job.Tenant = tenant;
            }
        };
        context.CronlynConfiguration.Add(c => c
            .AddEnqueueFilter<TestEnqueueFilter>()
            .AddJob<ParentTestJob, JsonObject?, JsonObject?>(parent, j => j.SendResultTo(client, path))
            .AddJob<ChildTestJob, JsonObject?>(child));
        await context.EnsureStartedAsync();
        context.LastJobId = await context.Scheduler.Chain()
            .Then<ParentTestJob>(new JsonObject { ["orderId"] = 981 })
            .Then<ChildTestJob>()
            .EnqueueAsync();
    }

    [Given(@"^the job ""([^""]+)"" returns (\{.*\}|null)((?:, retries \d+ times(?: except on any exception,)?)?) and sends its result to ""([^""]+)"" at ""([^""]+)""((?: signed with the secret ""[^""]+"")?)$")]
    public void GivenTheJobReturnsAndSends(string job, string result, string retriesPart, string client, string path, string secretPart)
    {
        state.Results[job] = JsonNode.Parse(result);
        var attempts = retriesPart.Length == 0 ? (int?)null : 1 + int.Parse(retriesPart.Split(' ')[2], CultureInfo.InvariantCulture);
        var secret = secretPart.Length == 0 ? null : secretPart[" signed with the secret \"".Length..^1];
        state.Secret = secret;
        if (secret is not null)
        {
            // Every log line of the run, to check the secret is in none of them.
            context.ServiceConfiguration.Add(services => services.AddSingleton<ILoggerProvider>(state.Logs));
        }

        void Register(CronlynBuilder c) => c.AddJob<ResultTestJob, JsonObject?, JsonNode?>(job, j =>
        {
            if (attempts is { } n)
            {
                var retry = RetryPolicy.Exponential(n, TimeSpan.FromSeconds(1));
                j.Retry = retriesPart.Contains("except on any exception", StringComparison.Ordinal) ? retry.DoNotRetry<Exception>() : retry;
            }

            j.SendResultTo(client, path, secret);
        });

        // The API and MCP host registers the job too, so it knows the delivery job as a real application does.
        context.CronlynConfiguration.Add(Register);
        context.McpCronlynConfiguration.Add(Register);
    }

    [Given(@"^the job ""([^""]+)"" throws on every attempt and sends its result to ""([^""]+)"" at ""([^""]+)""$")]
    public void GivenTheJobThrowsAndSends(string job, string client, string path)
    {
        context.Runs.Throw(job, () => new InvalidOperationException("The order cannot be imported."));
        context.CronlynConfiguration.Add(c => c.AddJob<ResultTestJob, JsonObject?, JsonNode?>(job, j => j.SendResultTo(client, path)));
    }

    [Given(@"^the job ""([^""]+)"" is enqueued with the tag ""([^""]+)"" ""([^""]+)"" for the tenant ""([^""]+)""$")]
    public void GivenTheJobIsEnqueuedWithATagForATenant(string job, string key, string value, string tenant)
        => state.Enqueue[job] = new EnqueueOptions { Tags = new Dictionary<string, string> { [key] = value }, Tenant = tenant };

    [Given(@"^the ""([^""]+)"" endpoint answers (\d+) with the header ""([^""]+)"" ""([^""]+)"", then (\d+)$")]
    public void GivenTheEndpointAnswersWithAHeaderThen(string client, int first, string header, string value, int then)
        => state.Endpoints[client].Answer = n =>
        {
            if (n > 1)
            {
                return new HttpResponseMessage((HttpStatusCode)then);
            }

            var response = new HttpResponseMessage((HttpStatusCode)first);
            response.Headers.Add(header, value);
            return response;
        };

    [Given(@"^the ""([^""]+)"" endpoint answers (\d+)(?: on every request)?$")]
    public void GivenTheEndpointAnswers(string client, int status)
        => state.Endpoints[client].Answer = _ => new HttpResponseMessage((HttpStatusCode)status);

    [Given(@"^the ""([^""]+)"" endpoint answers (\d+) with the body (.+)$")]
    public void GivenTheEndpointAnswersWithABody(string client, int status, string body)
        => state.Endpoints[client].Answer = _ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };

    [Given(@"^the ""([^""]+)"" endpoint answers (\d+) with the content type ""([^""]+)""$")]
    public void GivenTheEndpointAnswersWithAContentType(string client, int status, string contentType)
        => state.Endpoints[client].Answer = _ =>
        {
            var content = new ByteArrayContent("SO-1042"u8.ToArray());
            content.Headers.TryAddWithoutValidation("Content-Type", contentType).ShouldBeTrue();
            return new HttpResponseMessage((HttpStatusCode)status) { Content = content };
        };

    /// <summary>What a handler that follows a 301, 302 or 303 hands back: the answer to the GET it sent in place of the POST.</summary>
    [Given(@"^the ""([^""]+)"" endpoint redirects the POST to a GET that answers (\d+)$")]
    public void GivenTheEndpointRedirectsToAGet(string client, int status)
        => state.Endpoints[client].Answer = _ => new HttpResponseMessage((HttpStatusCode)status)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, new Uri("https://erp.example.test/orders/981")),
        };

    [Given(@"^the ""([^""]+)"" endpoint does not answer within (\d+) seconds on every request$")]
    public void GivenTheEndpointDoesNotAnswer(string client, int seconds)
    {
        seconds.ShouldBe(30); // the delivery's default timeout, which the When step lets elapse on each attempt
        state.NeverAnswers.Add(client);
        state.Endpoints[client].Answer = _ => null;
    }

    [Given(@"^a Slack channel ""([^""]+)"" with a fake webhook$")]
    public void GivenASlackChannel(string name)
    {
        if (state.Alerts is null)
        {
            var fake = state.Alerts = new FakeAlertEndpoints(() => context.Clock);
            context.ServiceConfiguration.Add(services => services.Replace(ServiceDescriptor.Singleton<AlertTransport>(fake)));
        }

        var url = state.AlertUrls[name] = new Uri($"https://alerts.example.com/slack/{name}");
        context.CronlynConfiguration.Add(c => c.AddAlerts(alerts => alerts.AddSlack(name, url.ToString())));
    }

    [Given(@"^the alert default channels are ""([^""]+)""$")]
    public void GivenTheAlertDefaultChannels(string name)
        => context.CronlynConfiguration.Add(c => c.AddAlerts(alerts => alerts.DefaultChannels = [name]));

    [Given(@"^the job ""([^""]+)"" has run and ""([^""]+)"" is dead-lettered$")]
    public async Task GivenTheJobHasRunAndTheDeliveryIsDeadLettered(string job, string delivery)
    {
        await RunAsync(job);
        (await JobAsync(delivery)).State.ShouldBe(JobState.DeadLettered);
    }

    [Given(@"^the job ""([^""]+)"" has run and ""([^""]+)"" waits for its next attempt$")]
    public async Task GivenTheJobHasRunAndTheDeliveryWaits(string job, string delivery)
    {
        await RunAsync(job);
        (await JobAsync(delivery)).State.ShouldBe(JobState.Scheduled);
    }

    // ---------------------------------------------------------------- running

    [When(@"^the job ""([^""]+)"" runs$")]
    public Task WhenTheJobRuns(string job) => RunAsync(job);

    [When(@"^the job ""([^""]+)"" is dead-lettered$")]
    public async Task WhenTheJobIsDeadLettered(string job)
    {
        await EnqueueAsync(job);
        await context.RunPendingAsync();
        (await JobAsync(job)).State.ShouldBe(JobState.DeadLettered);
    }

    [When(@"^(\d+) seconds pass$")]
    public Task WhenSecondsPass(int seconds) => context.AdvanceAsync(TimeSpan.FromSeconds(seconds));

    [When(@"^the job ""([^""]+)"" runs and every retry of ""([^""]+)"" is due$")]
    public async Task WhenTheJobRunsAndEveryRetryIsDue(string job, string delivery)
    {
        if (state.NeverAnswers.Count == 0)
        {
            await RunAsync(job);
            await context.RunPendingAsync();
            return;
        }

        // An attempt waiting on its answer keeps the node busy, so "idle" never comes: wait for each request, let the timeout elapse,
        // then move the clock to the retry.
        await EnqueueAsync(job);
        var endpoint = state.Endpoints[state.NeverAnswers.Single()];
        for (var attempt = 1; ; attempt++)
        {
            await context.UntilAsync(() => Task.FromResult(endpoint.Requests.Count >= attempt), $"attempt {attempt} of '{delivery}' posts");
            context.Clock.Advance(TimeSpan.FromSeconds(30));
            JobExecution? failed = null;
            await context.UntilAsync(
                async () => (failed = await context.FindLatestJobAsync(delivery)) is { State: JobState.Scheduled or JobState.DeadLettered } j && j.Attempt == attempt,
                $"attempt {attempt} of '{delivery}' times out");
            if (failed!.State == JobState.DeadLettered)
            {
                return;
            }

            // The attempt's end woke the node's loop, whose cycle may still run on the time before this move: it claims nothing, then arms its
            // poll on the new time, which never comes due. A wake makes the loop run one more cycle, on the new time, that claims the retry.
            context.Clock.SetUtcNow(failed.DueAt);
            context.FirstNode.Engine.Wake();
        }
    }

    [When(@"^the ""([^""]+)"" endpoint answers (\d+) and the job ""([^""]+)"" is replayed$")]
    public async Task WhenTheEndpointAnswersAndTheDeliveryIsReplayed(string client, int status, string delivery)
    {
        state.Endpoints[client].Answer = _ => new HttpResponseMessage((HttpStatusCode)status);
        (await context.Scheduler.RetryAsync((await JobAsync(delivery)).Id)).ShouldBeTrue();
        await context.WaitUntilIdleAsync();
    }

    // ---------------------------------------------------------------- outcomes

    [Then(@"^the job ""([^""]+)"" is ""(\w+)""((?: after \d+ attempts?)?)$")]
    public async Task ThenTheJobIs(string job, string jobState, string attemptsPart)
    {
        var execution = await JobAsync(job);
        execution.State.ToString().ShouldBe(jobState);
        if (attemptsPart.Length > 0)
        {
            (await context.JobStorage.GetAttemptsAsync(execution.Id)).Count.ShouldBe(int.Parse(attemptsPart.Split(' ')[2], CultureInfo.InvariantCulture));
        }
    }

    [Then(@"^the job ""([^""]+)"" is ""Scheduled"" with its next attempt (\d+) seconds after the first$")]
    public async Task ThenTheJobIsScheduledAfter(string job, int seconds)
    {
        var execution = await JobAsync(job);
        execution.State.ShouldBe(JobState.Scheduled);
        var first = (await context.JobStorage.GetAttemptsAsync(execution.Id)).ShouldHaveSingleItem();
        execution.DueAt.ShouldBe(first.StartedAt + TimeSpan.FromSeconds(seconds));
    }

    [Then(@"^the job ""([^""]+)"" is ""DeadLettered"" after 1 attempt with the code ""([^""]+)"" naming the status (\d+) and the client ""([^""]+)""$")]
    public async Task ThenTheJobIsRefused(string job, string code, int status, string client)
    {
        var execution = await JobAsync(job);
        execution.State.ShouldBe(JobState.DeadLettered);
        execution.ErrorCode.ShouldBe(code);
        var attempt = (await context.JobStorage.GetAttemptsAsync(execution.Id)).ShouldHaveSingleItem();
        attempt.ErrorCode.ShouldBe(code);
        attempt.ExceptionMessage.ShouldBe($"The HTTP client '{client}' refused the delivery with HTTP {status}.");
    }

    [Then(@"^the job ""([^""]+)"" is ""DeadLettered"" after 1 attempt with the code ""([^""]+)"" saying the client ""([^""]+)"" redirected it to a (\w+)$")]
    public async Task ThenTheJobIsRefusedForARedirect(string job, string code, string client, string method)
    {
        var execution = await JobAsync(job);
        execution.State.ShouldBe(JobState.DeadLettered);
        execution.ErrorCode.ShouldBe(code);
        var attempt = (await context.JobStorage.GetAttemptsAsync(execution.Id)).ShouldHaveSingleItem();
        attempt.ErrorCode.ShouldBe(code);
        attempt.ExceptionMessage.ShouldBe($"The HTTP client '{client}' redirected the delivery to a {method}; the result was not delivered.");
    }

    [Then(@"^the ""([^""]+)"" endpoint has received (\d+) POSTs? to ""([^""]+)""((?: with the body .+)?)$")]
    public void ThenTheEndpointHasReceived(string client, int count, string path, string bodyPart)
    {
        var requests = state.Endpoints[client].Requests.ToList();
        requests.Count.ShouldBe(count);
        foreach (var request in requests)
        {
            request.Method.ShouldBe(HttpMethod.Post);
            request.Path.ShouldBe(path);
            if (bodyPart.Length > 0)
            {
                ShouldBeJson(request.Body, bodyPart[" with the body ".Length..]);
            }
        }

        state.Request = requests[^1];
    }

    [Then(@"^the ""([^""]+)"" endpoint has received no request$")]
    public void ThenTheEndpointHasReceivedNoRequest(string client) => state.Endpoints[client].Requests.ShouldBeEmpty();

    [Then(@"^that request has the header ""([^""]+)"" ""([^""]+)""$")]
    public void ThenThatRequestHasTheHeader(string header, string value) => state.Request!.Headers.ShouldContainKeyAndValue(header, value);

    [Then(@"^that request has the header ""([^""]+)"" equal to the id of the ""([^""]+)"" job$")]
    public async Task ThenThatRequestHasTheHeaderEqualToTheId(string header, string job)
        => state.Request!.Headers.ShouldContainKeyAndValue(header, (await JobAsync(job)).Id.ToString());

    [Then(@"^that request has the headers ""([^""]+)"", ""([^""]+)"" and ""([^""]+)""$")]
    public void ThenThatRequestHasTheHeaders(string first, string second, string third)
    {
        state.Request = state.Endpoints.Values.SelectMany(e => e.Requests).ShouldHaveSingleItem();
        state.Request.Headers.Keys.ShouldContain(first);
        state.Request.Headers.Keys.ShouldContain(second);
        state.Request.Headers.Keys.ShouldContain(third);
    }

    [Then(@"^""([^""]+)"" equals the ""([^""]+)""$")]
    public void ThenTheHeaderEqualsTheOther(string header, string other)
        => state.Request!.Headers[header].ShouldBe(state.Request.Headers[other]);

    // Checked here from the spec's definition, not with Cronlyn's signer: a request signed wrongly by both would pass otherwise.
    [Then(@"^""webhook-signature"" verifies over the body with that secret under the Standard Webhooks scheme$")]
    public void ThenTheSignatureVerifies()
    {
        var request = state.Request!;
        var secret = state.Secret!;
        var timestamp = request.Headers["webhook-timestamp"];
        timestamp.ShouldBe(request.At.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        var key = Convert.FromBase64String(secret["whsec_".Length..]);
        var signed = Encoding.UTF8.GetBytes($"{request.Headers["webhook-id"]}.{timestamp}.{request.Body}");
        request.Headers["webhook-signature"].ShouldBe($"v1,{Convert.ToBase64String(HMACSHA256.HashData(key, signed))}");
    }

    [Then(@"^no stored job, attempt, log line or audit entry contains ""([^""]+)""$")]
    public async Task ThenNothingStoredOrLoggedContains(string secret)
    {
        var jobs = (await context.JobStorage.QueryJobsAsync(new JobQuery())).Items;
        jobs.Count.ShouldBe(2); // the job and its delivery
        foreach (var job in jobs)
        {
            JsonSerializer.Serialize(job).ShouldNotContain(secret);
            JsonSerializer.Serialize(await context.JobStorage.GetAttemptsAsync(job.Id)).ShouldNotContain(secret);
        }

        state.Logs.Entries.ShouldNotBeEmpty();
        foreach (var log in state.Logs.Entries)
        {
            $"{log.Message} {log.Exception} {string.Join(" ", log.Scope)}".ShouldNotContain(secret);
        }

        JsonSerializer.Serialize((await context.JobStorage.QueryAuditAsync(new AuditQuery())).Items).ShouldNotContain(secret);
    }

    [Then(@"^a job ""([^""]+)"" exists with the tag ""([^""]+)"" set to the id of the ""([^""]+)"" job$")]
    public async Task ThenAJobExistsWithTheTag(string delivery, string tag, string job)
    {
        state.Delivery = await JobAsync(delivery);
        state.Delivery.Tags.ShouldContainKeyAndValue(tag, (await JobAsync(job)).Id.ToString());
    }

    [Then(@"^it carries the tag ""([^""]+)"" ""([^""]+)"" and the tenant ""([^""]+)""$")]
    public void ThenItCarriesTheTagAndTheTenant(string key, string value, string tenant)
    {
        state.Delivery!.Tags.ShouldContainKeyAndValue(key, value);
        state.Delivery.Tags.Count.ShouldBe(2); // that tag and cronlyn.source-job
        state.Delivery.Tenant.ShouldBe(tenant);
    }

    [Then(@"^the jobs ""([^""]+)"" and ""([^""]+)"" exist, each with the tag ""([^""]+)"" ""([^""]+)"" and the tenant ""([^""]+)""$")]
    public async Task ThenTheJobsExistWithTheTagAndTenant(string first, string second, string key, string value, string tenant)
    {
        foreach (var name in new[] { first, second })
        {
            var job = await JobAsync(name);
            job.Tags.ShouldContainKeyAndValue(key, value);
            job.Tenant.ShouldBe(tenant);
        }
    }

    [Then(@"^no job ""([^""]+)"" exists$")]
    public async Task ThenNoJobExists(string job) => (await context.FindLatestJobAsync(job)).ShouldBeNull();

    [Then(@"^both requests to ""([^""]+)"" carried the same ""([^""]+)""$")]
    public void ThenBothRequestsCarriedTheSameHeader(string client, string header)
    {
        var requests = state.Endpoints[client].Requests.ToList();
        requests.Count.ShouldBe(2);
        requests[1].Headers[header].ShouldBe(requests[0].Headers[header]);
    }

    [Then(@"^the summary of the ""([^""]+)"" job is '(.*)'$")]
    public async Task ThenTheSummaryIs(string job, string summary)
        => (await context.JobStorage.GetAttemptsAsync((await JobAsync(job)).Id)).ShouldHaveSingleItem().Summary.ShouldBe(summary);

    [Then(@"^the last request to ""([^""]+)"" has the body (.+) and the same ""([^""]+)"" as the first$")]
    public void ThenTheLastRequestHasTheBodyAndTheSameHeader(string client, string body, string header)
    {
        var requests = state.Endpoints[client].Requests.ToList();
        requests.Count.ShouldBe(2);
        ShouldBeJson(requests[^1].Body, body);
        requests[^1].Headers[header].ShouldBe(requests[0].Headers[header]);
    }

    [Then(@"^the ""([^""]+)"" webhook has received 1 message saying ""([^""]+)"" is failing$")]
    public async Task ThenTheWebhookSaysFailing(string channel, string job)
    {
        await context.WaitUntilIdleAsync();
        var post = state.Alerts!.To(state.AlertUrls[channel]).ShouldHaveSingleItem();
        ((string?)JsonNode.Parse(post.Body)!["text"]).ShouldStartWith($"{job} is failing: its last execution was dead-lettered (");
    }

    // ---------------------------------------------------------------- helpers

    private async Task EnqueueAsync(string job)
    {
        await context.EnsureStartedAsync();

        // Not context.EnqueueAsync: it would register the name as a TestJob, and the sending job is a ResultTestJob.
        context.LastJobId = await context.Scheduler.EnqueueAsync(job, null, state.Enqueue.GetValueOrDefault(job));
    }

    private async Task RunAsync(string job)
    {
        await EnqueueAsync(job);
        await context.WaitUntilIdleAsync();
    }

    private async Task<JobExecution> JobAsync(string name) => (await context.FindLatestJobAsync(name)).ShouldNotBeNull();

    private static void ShouldBeJson(string actual, string expected)
        => JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected)).ShouldBeTrue($"{actual} is not {expected}");
}
