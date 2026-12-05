# Integrations

Cronlyn connects jobs to the systems around them. A job can send its result to another system's HTTP endpoint, an ERP, an accounting API, a partner, through a delivery job that is retried, replayed and alerted like any other, with no code of yours.

## Send a job's result

```csharp
builder.Services.AddTransient<ErpTokenHandler>();
builder.Services.AddHttpClient("erp", c => c.BaseAddress = new("https://erp.example.com/"))
    .AddHttpMessageHandler<ErpTokenHandler>();          // OAuth, mTLS, proxy: plain HttpClient

builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddImportOrderJob(job =>
        job.SendResultTo("erp", "api/orders", signingSecret: builder.Configuration["Erp:Secret"]));
});

public sealed record ShopifyOrder(long Id);
public sealed record ErpOrder(long OrderId, decimal Total);

[CronlynJob("import-order")]
public sealed class ImportOrder : IJob<ShopifyOrder, ErpOrder>
{
    public Task<ErpOrder> ExecuteAsync(ShopifyOrder payload, JobContext context, CancellationToken cancellationToken)
        => Task.FromResult(new ErpOrder(payload.Id, 42.5m));
}

public sealed class ErpTokenHandler : DelegatingHandler;   // adds the access token to each request
```

When `import-order` succeeds, Cronlyn enqueues the job `import-order:send`, which POSTs the `ErpOrder` result to `https://erp.example.com/api/orders`. A failed attempt sends nothing, and a dead-lettered `import-order` never sends.

`job.SendResultTo(httpClientName, path, signingSecret)` works on any job that returns a result (`IJob<TPayload, TResult>`). The path is resolved against the client's base address as `HttpClient` does: keep the trailing `/` on the base address, and no leading `/` on the path, which the [startup checks](#startup-checks) refuse.

### The request

- **The body is the result, as is**: the `TResult` serialized as JSON, with no envelope, so the receiver keeps its own contract. A `null` result is posted as `null`.
- **`Content-Type`** is `application/json; charset=utf-8`.
- **`Idempotency-Key`** is the id of the `import-order:send` job. It is the same on every attempt and every replay of that delivery: the receiver dedupes on it.
- With a signing secret, the request also carries the [Standard Webhooks](#sign-the-request) headers.

### A delivery is a job

`import-order:send` is an ordinary job: the dashboard, `IJobScheduler`, the MCP server and the HTTP API show it, filter it and replay it like any other. It takes from `import-order`:

| From the sending job | On the delivery |
| --- | --- |
| Its result | The payload, shown under the [payload rules](security.md#payloads) |
| Its tags and tenant | The same tags and tenant, plus the tag `cronlyn.source-job` = the sending job's id |
| `job.Retry` and `job.Queue` | The same retry policy and queue |
| `job.Timeout` | The time the target has to answer; 30 seconds when the job sets no timeout |
| `job.AlertChannels` | The same channels, else `alerts.DefaultChannels` |

To find the delivery of one execution, filter on its tag: `JobFilter.Tags = { ["cronlyn.source-job"] = id }`, or `/cronlyn?tag=cronlyn.source-job:<id>` in the dashboard. Keys starting with `cronlyn.` are reserved, so only Cronlyn sets that tag.

### What the target answers

| Answer | Outcome |
| --- | --- |
| `2xx` | The delivery succeeds |
| `408`, `429`, `5xx`, a network error, or no answer within the timeout | A failed attempt: retried with the job's [retry policy](execution.md#retries); a `Retry-After` header (seconds or a date) replaces the policy's delay, and the attempt still counts |
| Any other `3xx` or `4xx` | Dead-lettered at once, without retrying, with code `CRN-DELIVERY-REFUSED` naming the HTTP status and the client |
| A redirect the client followed that turned the POST into a `GET` (`301`, `302`, `303`) | Dead-lettered at once with code `CRN-DELIVERY-REFUSED`, whatever the `GET` answered: the result was not delivered |

When the target answers, the delivery's [run report](jobs.md#run-report) says what it answered: `<status> from <client>: <the first 200 characters of the response body>`, for example `201 from erp: {"erpId": "SO-1042"}`. The summary is redacted like every summary. A body that cannot be read, such as one in an unknown charset, leaves the summary with nothing after `201 from erp:`; the status alone decides the outcome.

### Replay and alerts

A dead-lettered delivery is [replayed](execution.md#dead-letter-and-replay) like any job, from the dashboard, the MCP tool `retry_job` or `IJobScheduler.RetryAsync`. The replay posts the same body with the same `Idempotency-Key`, so a receiver that stored the first attempt sees a duplicate, not a second order. Fix the receiver, then replay.

The first dead letter of `import-order:send` opens a `Failing` [alert](alerts.md) for it on the channels above.

### Sign the request

With a `signingSecret`, each request carries the three headers of [Standard Webhooks](https://www.standardwebhooks.com/), so the receiver can check it came from you and was not changed:

| Header | Value |
| --- | --- |
| `webhook-id` | The `Idempotency-Key` |
| `webhook-timestamp` | The time of the attempt, in Unix seconds |
| `webhook-signature` | `v1,<base64 HMAC-SHA256>` of `{webhook-id}.{webhook-timestamp}.{body}`, keyed with the secret |

The secret is the base64 key, with or without the `whsec_` prefix of the Standard Webhooks form. Any Standard Webhooks library verifies the request; it also rejects a timestamp more than a few minutes old, so a request replayed later by someone else fails.

The signing secret stays in memory: it is never stored, logged, put in the delivery's payload or metadata, or written to the audit log or an exception message. Read it from configuration or a secret store, never from source code.

### The client is yours

Cronlyn resolves the named client from `IHttpClientFactory` and adds nothing to it but the headers above. Authentication, proxies, certificates and handlers are those you registered with `AddHttpClient`. Only its `HttpClient.Timeout` is lifted: `job.Timeout` alone limits the wait, on the engine's clock.

That includes redirects: .NET's default handler follows them. A `307` or `308` keeps the POST and its body, and the delivery counts by the final answer. A `301`, `302` or `303` turns it into a `GET` with no body, so Cronlyn dead-letters the delivery with `CRN-DELIVERY-REFUSED` rather than record a success: point the base address at the target's final address. When the target must not redirect at all, set `AllowAutoRedirect = false` on the primary handler, and every `3xx` then dead-letters the delivery:

```csharp
builder.Services.AddHttpClient("erp", c => c.BaseAddress = new("https://erp.example.com/"))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
```

### Startup checks

A misconfigured delivery throws a `CronlynException` `CRN-INVALID-REQUEST`: the job, path and secret checks from `AddCronlyn(...)`, when the services are configured, and the client checks when the host starts. It is thrown when:

- the job returns no result (`IJob`, `IJob<TPayload>` or a delegate job): there is nothing to send;
- the path is not a relative URI, or starts with `/`: give `api/orders`, not `/api/orders`;
- the signing secret is not a Standard Webhooks secret (a base64 key, with or without `whsec_`): the error names the job, never the secret;
- the client has no absolute base address, which is also the case for a name never registered with `AddHttpClient`; the error names the client and the job;
- the base address uses plain `http://` outside `localhost` and loopback addresses: the client must use HTTPS. `http://localhost:5080/` is accepted, for a receiver on your machine.
