using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Cronlyn.Api;
using Cronlyn.Engine;
using Cronlyn.Specs.Steps.Shared;
using Cronlyn.Storage;

namespace Cronlyn.Specs.Steps.Api;

/// <summary>The payload Shopify posts for an order, trimmed to what the scenarios assert.</summary>
public sealed record ShopifyOrder(long Id, [property: JsonPropertyName("total_price")] string? TotalPrice);

/// <summary>The payload a GitHub push maps to.</summary>
public sealed record PushEvent(string Event, string Repository);

/// <summary>A job that does nothing: the MCP host stores webhook jobs and never runs them.</summary>
public sealed class WebhookJob<TPayload> : IJob<TPayload>
{
    public Task ExecuteAsync(TPayload payload, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// WebhookTriggers.feature: webhooks mapped by <c>MapCronlynWebhooks</c> in the MCP host (client mode over the scenario's storage and clock),
/// called with bodies signed as each sender signs them.
/// </summary>
[Binding]
[Scope(Feature = "Webhook triggers")]
public sealed class WebhookSteps(CronlynTestContext context) : IDisposable
{
    /// <summary>The secret the mapping scenarios' GitHub webhook is signed with.</summary>
    private const string GitHubSecret = "gh_test";

    /// <summary>How each webhook's sender signs a body with a secret, and the secret it is configured with, by webhook name.</summary>
    private readonly Dictionary<string, (string Secret, Action<HttpRequestMessage, byte[], string> Sign)> _senders = [];

    /// <summary>The jobs registered on each webhook name, in order.</summary>
    private readonly Dictionary<string, List<string>> _jobs = [];

    private readonly List<(HttpResponseMessage Response, string Body)> _responses = [];
    private JobExecution? _job;

    // ---------------------------------------------------------------- webhooks

    [Given(@"^the webhooks are mapped at ""([^""]+)""$")]
    public void GivenTheWebhooksAreMappedAt(string path) => context.WebhookPattern = path;

    [Given(@"^the job ""([^""]+)"" takes a ShopifyOrder and runs on the webhook ""([^""]+)"" verified by HMAC-SHA256 in ""([^""]+)"", base64, with the secret ""([^""]+)""$")]
    public void GivenAShopifyWebhook(string job, string hook, string header, string secret)
    {
        _senders[hook] = (secret, (request, body, key) => request.Headers.Add(header, Convert.ToBase64String(Hmac(key, body))));
        AddJob<ShopifyOrder>(job, hook, h => h.VerifyHmac(header, secret, HmacEncoding.Base64));
    }

    [Given(@"^the job ""([^""]+)"" runs on the webhook ""([^""]+)"" verified by HMAC-SHA256 in ""([^""]+)"", hex with the prefix ""([^""]+)"", with the secret ""([^""]+)"", deduplicated by ""([^""]+)""$")]
    public void GivenAGitHubWebhook(string job, string hook, string header, string prefix, string secret, string deliveryHeader)
    {
        SignAsGitHub(hook, header, prefix, secret);
        AddJob<JsonObject?>(job, hook, h =>
        {
            h.VerifyHmac(header, secret, HmacEncoding.Hex, prefix);
            h.DeliveryIdHeader = deliveryHeader;
        });
    }

    [Given(@"^the job ""([^""]+)"" runs on the webhook ""([^""]+)"" verified by Standard Webhooks with the secret ""([^""]+)""$")]
    public void GivenAStandardWebhook(string job, string hook, string secret)
    {
        _senders[hook] = (secret, (request, body, key) => SignStandard(request, body, key, $"msg_{Guid.NewGuid():N}", context.Clock.GetUtcNow()));
        AddJob<JsonObject?>(job, hook, h => h.VerifyStandardWebhooks(secret));
    }

    [Given(@"^the job ""([^""]+)"" runs on the webhook ""([^""]+)"" that requires an API key$")]
    public void GivenAnApiKeyWebhook(string job, string hook) => AddJob<JsonObject?>(job, hook, h => h.RequireApiKey());

    [Given(@"^the job ""([^""]+)"" runs on the webhook ""([^""]+)"" verified by a rule that accepts only the header ""([^""]+)"" ""([^""]+)""$")]
    public void GivenARuleWebhook(string job, string hook, string header, string value)
        => AddJob<JsonObject?>(job, hook, h => h.Verify(request => request.Header(header) == value));

    [Given(@"^the job ""([^""]+)"" takes a PushEvent and runs on the webhook ""([^""]+)"" that maps the header ""([^""]+)"" and the body's ""repository\.full_name""$")]
    public void GivenAMappedWebhook(string job, string hook, string header)
    {
        SignAsGitHub(hook, "X-Hub-Signature-256", "sha256=", GitHubSecret);
        // The verifier and the map chain.
        AddJob<PushEvent>(job, hook, h => h
            .VerifyHmac("X-Hub-Signature-256", GitHubSecret, HmacEncoding.Hex, "sha256=")
            .Map(request => new PushEvent(request.Header(header)!, (string)request.Json!["repository"]!["full_name"]!)));
    }

    [Given(@"^the job ""([^""]+)"" runs on the webhook ""([^""]+)"" that maps a ""ping"" event to nothing$")]
    public void GivenAWebhookThatIgnoresPings(string job, string hook)
    {
        SignAsGitHub(hook, "X-Hub-Signature-256", "sha256=", GitHubSecret);
        AddJob<PushEvent>(job, hook, h =>
        {
            h.VerifyHmac("X-Hub-Signature-256", GitHubSecret, HmacEncoding.Hex, "sha256=");
            h.Map(request => request.Header("X-GitHub-Event") == "ping"
                ? null
                : new PushEvent(request.Header("X-GitHub-Event")!, (string)request.Json!["repository"]!["full_name"]!));
        });
    }

    [Given(@"^the job ""([^""]+)"" runs on the webhook ""([^""]+)"" with no verifier$")]
    public void GivenAWebhookWithNoVerifier(string job, string hook) => AddJob<JsonObject?>(job, hook, _ => { });

    // Scoped, so it wins over the shared step, which lets the start's exception propagate.
    [When(@"^the application starts$")]
    public async Task WhenTheApplicationStarts()
    {
        try
        {
            await context.EnsureMcpHostAsync();
        }
        catch (CronlynException exception)
        {
            context.LastException = exception;
        }
    }

    // ---------------------------------------------------------------- requests

    [When(@"^a client posts (\{.*\}|""[^""]*"") to ""([^""]+)"" signed with ""([^""]+)""$")]
    public Task WhenAClientPostsSignedWith(string body, string path, string secret) => PostSignedAsync(path, Bytes(body), secret);

    [When(@"^a client posts (\{.*\}) to ""([^""]+)"", signed, with ""([^""]+)"" ""([^""]+)""$")]
    public Task WhenAClientPostsSignedWithAHeader(string body, string path, string header, string value)
        => PostSignedAsync(path, Bytes(body), secret: null, request => request.Headers.Add(header, value));

    [When(@"^a client posts (\{.*\}) to ""([^""]+)"" without the header ""([^""]+)""$")]
    public Task WhenAClientPostsWithoutTheHeader(string body, string path, string header)
        => PostAsync(path, Bytes(body), request => request.Headers.Remove(header));

    [When(@"^a client posts the same signed body twice to ""([^""]+)"" with ""([^""]+)"" ""([^""]+)""$")]
    public async Task WhenAClientPostsTheSameBodyTwice(string path, string header, string value)
    {
        var body = Bytes("""{"ref": "refs/heads/main"}""");
        await PostSignedAsync(path, body, secret: null, request => request.Headers.Add(header, value));
        await PostSignedAsync(path, body, secret: null, request => request.Headers.Add(header, value));
    }

    [When(@"^a client posts (\{.*\}) to ""([^""]+)"" signed under Standard Webhooks with the id ""([^""]+)"" and the current time$")]
    public Task WhenAClientPostsUnderStandardWebhooks(string body, string path, string id)
        => PostAsync(path, Bytes(body), request => SignStandard(request, Bytes(body), _senders[NameOf(path)].Secret, id, context.Clock.GetUtcNow()));

    [When(@"^a client posts (\{.*\}) to ""([^""]+)"" signed under Standard Webhooks with a timestamp (\d+) minutes old$")]
    public Task WhenAClientPostsAnOldStandardWebhook(string body, string path, int minutes)
        => PostAsync(path, Bytes(body), request => SignStandard(
            request, Bytes(body), _senders[NameOf(path)].Secret, "msg_2KWPBgLlAfxdpx2AI54pPJ85f4W", context.Clock.GetUtcNow() - TimeSpan.FromMinutes(minutes)));

    [When(@"^a client posts (\{.*\}) to ""([^""]+)"" with the key ""([^""]+)""$")]
    public Task WhenAClientPostsWithTheKey(string body, string path, string key)
        => PostAsync(path, Bytes(body), request => request.Headers.Add(CronlynApiKeys.Header, context.ApiKeyValues[key]));

    [When(@"^a client posts (\{.*\}) to ""([^""]+)"" with the header ""([^""]+)"" ""([^""]+)""$")]
    public Task WhenAClientPostsWithTheHeader(string body, string path, string header, string value)
        => PostAsync(path, Bytes(body), request => request.Headers.Add(header, value));

    [When(@"^a client posts a body of (\d+) bytes to ""([^""]+)""$")]
    public Task WhenAClientPostsABodyOf(int size, string path) => PostAsync(path, Encoding.ASCII.GetBytes(new string('a', size)), null);

    [When(@"^a client posts (\{.*\}) to ""([^""]+)""$")]
    public Task WhenAClientPosts(string body, string path) => PostAsync(path, Bytes(body), null);

    // ---------------------------------------------------------------- answers

    [Then(@"^the response is HTTP (\d+)$")]
    public void ThenTheResponseIs(int status) => ((int)Last.Response.StatusCode).ShouldBe(status, Last.Body);

    [Then(@"^the response is HTTP 202 with the id of a new ""([^""]+)"" job$")]
    public async Task ThenTheResponseIsANewJob(string name)
    {
        ThenTheResponseIs(202);
        var id = JobId.Parse(JsonNode.Parse(Last.Body)!["jobId"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        _job = (await Storage.GetJobAsync(id)).ShouldNotBeNull();
        _job.JobName.ShouldBe(name);
    }

    [Then(@"^that job's payload is (.+)$")]
    public void ThenThatJobsPayloadIs(string payload) => ShouldBeJson(_job.ShouldNotBeNull().Payload!, payload);

    [Then(@"^that job is ""([^""]+)""$")]
    public void ThenThatJobIs(string state) => _job.ShouldNotBeNull().State.ToString().ShouldBe(state);

    [Then(@"^the response is HTTP (\d+) with the code ""([^""]+)""$")]
    public void ThenTheResponseIsAProblem(int status, string code)
    {
        ThenTheResponseIs(status);
        Last.Response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        var problem = JsonNode.Parse(Last.Body)!;
        problem["code"]!.GetValue<string>().ShouldBe(code);
        problem["status"]!.GetValue<int>().ShouldBe(status);
        problem["detail"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        problem["fix"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
    }

    [Then(@"^the response is HTTP (\d+) with the code ""([^""]+)"" saying the timestamp is outside the 5-minute window$")]
    public void ThenTheResponseSaysTheTimestampIsOutsideTheWindow(int status, string code)
    {
        ThenTheResponseIsAProblem(status, code);
        JsonNode.Parse(Last.Body)!["detail"]!.GetValue<string>().ShouldBe("The webhook 'clerk' was refused: its timestamp is outside the 5-minute window.");
    }

    [Then(@"^the response is HTTP 200 with the body (.+)$")]
    public void ThenTheResponseIsOkWithTheBody(string body)
    {
        ThenTheResponseIs(200);
        ShouldBeJson(Last.Body, body);
    }

    [Then(@"^both responses are HTTP 202 with the same job id$")]
    public void ThenBothResponsesHaveTheSameJobId()
    {
        _responses.Count.ShouldBe(2);
        _responses.ShouldAllBe(r => (int)r.Response.StatusCode == 202);
        var ids = _responses.Select(r => JsonNode.Parse(r.Body)!["jobId"]!.GetValue<string>()).ToList();
        ids[1].ShouldBe(ids[0]);
    }

    // ---------------------------------------------------------------- jobs

    [Then(@"^no ""([^""]+)"" job exists$")]
    public async Task ThenNoJobExists(string name) => (await JobsAsync(name)).ShouldBeEmpty();

    [Then(@"^(\d+) ""([^""]+)"" jobs? exists?$")]
    public async Task ThenJobsExist(int count, string name) => (await JobsAsync(name)).Count.ShouldBe(count);

    [Then(@"^the ""([^""]+)"" job has the idempotency key ""([^""]+)""$")]
    public async Task ThenTheJobHasTheIdempotencyKey(string name, string key)
        => (await JobsAsync(name)).ShouldHaveSingleItem().IdempotencyKey.ShouldBe(key);

    [Then(@"^the ""([^""]+)"" job's payload is (.+)$")]
    public async Task ThenTheJobsPayloadIs(string name, string payload)
        => ShouldBeJson((await JobsAsync(name)).ShouldHaveSingleItem().Payload!, payload);

    [Then(@"^no stored job, log line, audit entry or ProblemDetails contains ""([^""]+)""$")]
    public async Task ThenNothingContains(string secret)
    {
        var jobs = (await Storage.QueryJobsAsync(new JobQuery())).Items;
        jobs.Count.ShouldBe(1);
        JsonSerializer.Serialize(jobs).ShouldNotContain(secret);
        foreach (var log in context.McpLogs.Entries)
        {
            $"{log.Message} {log.Exception} {string.Join(" ", log.Scope)}".ShouldNotContain(secret);
        }

        var audit = (await Storage.QueryAuditAsync(new AuditQuery())).Items;
        audit.ShouldNotBeEmpty();
        JsonSerializer.Serialize(audit).ShouldNotContain(secret);
        _responses.Count.ShouldBe(2);
        _responses.ShouldAllBe(r => !r.Body.Contains(secret, StringComparison.Ordinal));
        _responses[1].Response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json"); // the refusal
    }

    // ---------------------------------------------------------------- startup

    [Then(@"^startup fails with ""([^""]+)"" naming the webhook ""([^""]+)"" and the job ""([^""]+)""$")]
    public void ThenStartupFailsNamingTheJob(string code, string hook, string job)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The webhook '{hook}' of the job '{job}' has no verifier; it needs exactly one.");
    }

    [Then(@"^startup fails with ""([^""]+)"" naming the webhook ""([^""]+)"" and both jobs$")]
    public void ThenStartupFailsNamingBothJobs(string code, string hook)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The webhook '{hook}' is used by the jobs '{_jobs[hook][0]}' and '{_jobs[hook][1]}'.");
    }

    [Then(@"^startup fails with ""([^""]+)"" saying the secret of the webhook ""([^""]+)"" is not a Standard Webhooks secret$")]
    public void ThenStartupFailsSayingTheSecretIsInvalid(string code, string hook)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The secret of the webhook '{hook}' is not a Standard Webhooks secret."); // names the webhook, never the secret
    }

    public void Dispose()
    {
        foreach (var (response, _) in _responses)
        {
            response.Dispose();
        }
    }

    // ---------------------------------------------------------------- helpers

    private (HttpResponseMessage Response, string Body) Last => _responses.Count > 0 ? _responses[^1] : throw new InvalidOperationException("No request was sent.");

    private IJobStorage Storage => ReplaySteps.StorageOf(context);

    private void AddJob<TPayload>(string job, string hook, Action<WebhookOptions<TPayload>> configure)
    {
        (_jobs.TryGetValue(hook, out var jobs) ? jobs : _jobs[hook] = []).Add(job);
        context.McpCronlynConfiguration.Add(c => c.AddJob<WebhookJob<TPayload>, TPayload>(job, j => j.RunOnWebhook(hook, configure)));
    }

    private void SignAsGitHub(string hook, string header, string prefix, string secret)
        => _senders[hook] = (secret, (request, body, key) => request.Headers.Add(header, prefix + Convert.ToHexStringLower(Hmac(key, body))));

    /// <summary>The Standard Webhooks headers, signed as the reference libraries sign (the signer is checked against their test vector in Cronlyn.Tests).</summary>
    private static void SignStandard(HttpRequestMessage request, byte[] body, string secret, string id, DateTimeOffset timestamp)
    {
        request.Headers.Add("webhook-id", id);
        request.Headers.Add("webhook-timestamp", StandardWebhooks.UnixSeconds(timestamp));
        request.Headers.Add("webhook-signature", StandardWebhooks.Sign(secret, id, timestamp, Encoding.UTF8.GetString(body)));
    }

    private static byte[] Hmac(string secret, byte[] body) => HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);

    private Task PostSignedAsync(string path, byte[] body, string? secret, Action<HttpRequestMessage>? configure = null)
    {
        var sender = _senders[NameOf(path)];
        return PostAsync(path, body, request =>
        {
            sender.Sign(request, body, secret ?? sender.Secret);
            configure?.Invoke(request);
        });
    }

    private async Task PostAsync(string path, byte[] body, Action<HttpRequestMessage>? configure)
    {
        using var http = await context.CreateMcpHttpClientAsync(token: null);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative))
        {
            Content = new ByteArrayContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } },
        };
        configure?.Invoke(request);
        var response = await http.SendAsync(request);
        _responses.Add((response, await response.Content.ReadAsStringAsync()));
    }

    private async Task<List<JobExecution>> JobsAsync(string name) => [.. (await Storage.QueryJobsAsync(new JobQuery { JobName = name })).Items];

    private static string NameOf(string path) => path[(path.LastIndexOf('/', StringComparison.Ordinal) + 1)..];

    /// <summary>The bytes of a body written in a step: JSON as is, or a quoted text without its quotes.</summary>
    private static byte[] Bytes(string body) => Encoding.UTF8.GetBytes(body is ['"', .. var text, '"'] ? text : body);

    private static void ShouldBeJson(string actual, string expected)
        => JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected)).ShouldBeTrue($"{actual} is not {expected}");
}
