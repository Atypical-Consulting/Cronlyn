# Integrations

Cronlyn connects jobs to the systems around them. Another system's signed webhook, from Shopify, GitHub, Stripe or your own services, can [enqueue a job](#trigger-a-job-from-a-webhook), once per delivery. A system that cannot call you, an ERP, a helpdesk API, a table, a mailbox, can be [polled](#trigger-a-job-by-polling): you write the read, Cronlyn keeps the cursor and enqueues one job per new item. A file that lands in a folder can [run a job](#trigger-a-job-when-a-file-lands), once it is complete and once across nodes. A job can send its result to another system's HTTP endpoint, an ERP, an accounting API, a partner, through a delivery job that is retried, replayed and alerted like any other, with no code of yours.

## Trigger a job from a webhook

```csharp
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.AddApi();

    cronlyn.AddImportOrderJob(job =>                    // IJob<ShopifyOrder, ErpOrder>
        job.RunOnWebhook("shopify", hook => hook.VerifyHmac(
            "X-Shopify-Hmac-Sha256", builder.Configuration["Shopify:Secret"]!, HmacEncoding.Base64)));
});

var app = builder.Build();
app.MapCronlynWebhooks();                               // POST /cronlyn/hooks/{name}
```

A POST to `/cronlyn/hooks/shopify` with a valid signature enqueues `import-order` with the body as its `ShopifyOrder` payload and answers `202 {"jobId": "..."}` at once, before the job runs. The job then runs, retries and alerts like any other; code, schedules and the MCP server can still enqueue it too.

`job.RunOnWebhook(name, hook => ...)` gives the job one webhook, under a name unique in the application. `app.MapCronlynWebhooks(path)` maps them all under `path` (`/cronlyn/hooks` by default) and needs `cronlyn.AddApi()`.

### Verify the sender

Each webhook has exactly one verifier; a webhook with none, or with two, fails the [startup](#webhook-startup-checks). Each verifier and `Map` return the options, so they chain: `hook => hook.VerifyStandardWebhooks(secret).Map(...)`. The body is verified before it is parsed, every signature is compared in constant time, and the secret stays in memory.

| Verifier | Checks |
| --- | --- |
| `hook.VerifyStandardWebhooks(secret)` | The [Standard Webhooks](https://www.standardwebhooks.com/) headers `webhook-id`, `webhook-timestamp` and `webhook-signature` (Svix, Clerk, Resend, and Cronlyn's own [signed deliveries](#sign-the-request)): any `v1,` signature in the list matches, so the sender can rotate its key, and the timestamp is less than 5 minutes away from now. The secret is the base64 key, with or without `whsec_` |
| `hook.VerifyHmac(header, secret, encoding, prefix)` | The HMAC-SHA256 of the raw body, keyed with the secret's UTF-8 bytes, is the value of `header`, in `HmacEncoding.Hex` or `HmacEncoding.Base64`, after `prefix` (such as `sha256=`) |
| `hook.RequireApiKey()` | An [API key](security.md#api-keys) with `jobs:write`, sent as for the HTTP API (`X-Api-Key` or `Authorization: Bearer`); `Authorize` rules apply to the job. The webhook's job does not need to be in `s.ExposeJobs`: its name is fixed in code |
| `hook.Verify(request => ...)` | Your rule alone: return `true` to accept the request. For any other scheme |

GitHub signs with a hex HMAC after `sha256=` and sends a delivery id:

```csharp
cronlyn.AddOnPushJob(job =>                             // IJob<PushEvent>
    job.RunOnWebhook("github", hook =>
    {
        hook.VerifyHmac("X-Hub-Signature-256", builder.Configuration["GitHub:Secret"]!, HmacEncoding.Hex, prefix: "sha256=");
        hook.DeliveryIdHeader = "X-GitHub-Delivery";
    }));
```

A Standard Webhooks sender, such as Clerk, needs the secret only:

```csharp
cronlyn.AddSyncUserJob(job =>
    job.RunOnWebhook("clerk", hook => hook.VerifyStandardWebhooks(builder.Configuration["Clerk:Secret"]!)));
```

Stripe signs `{t}.{body}` and sends `t=...,v1=...` in `Stripe-Signature`: verify it with a rule, here with the official `Stripe.net` library:

```csharp
using System.Text;
using Stripe;

var stripeSecret = builder.Configuration["Stripe:Secret"]!;
cronlyn.AddChargeSyncJob(job =>
    job.RunOnWebhook("stripe", hook => hook.Verify(request =>
    {
        try
        {
            EventUtility.ValidateSignature(Encoding.UTF8.GetString(request.Body.Span), request.Header("Stripe-Signature"), stripeSecret);
            return true;
        }
        catch (StripeException)
        {
            return false;
        }
    })));
```

### Map the request to the payload

Without `Map`, the body is deserialized into the job's payload type with its generated JSON metadata. `hook.Map(request => ...)` builds the payload from the request instead; returning `null` ignores the call, which answers `200 {"ignored": true}` and enqueues nothing:

```csharp
hook.Map(request => request.Header("X-GitHub-Event") == "ping"
    ? null
    : new PushEvent(request.Header("X-GitHub-Event")!, (string)request.Json!["repository"]!["full_name"]!));
```

A `WebhookRequest` has `Header(name)` and `Query(name)` (null when absent), `Body`, the raw bytes, and `Json`, the body parsed on first use. It holds no ASP.NET Core type.

### Once per delivery

Senders retry a webhook when the receiver is slow. The delivery id becomes the job's [idempotency key](execution.md#idempotency-keys), so a retry within the idempotency window (24 hours) returns the same job id and runs nothing again:

- under `VerifyStandardWebhooks`, the `webhook-id` header;
- otherwise the header named by `hook.DeliveryIdHeader`, such as `X-GitHub-Delivery`. Without one, each call enqueues a job.

### Answers

The checks run in this order, and the first that fails answers:

| Answer | When |
| --- | --- |
| `404` `CRN-NOT-FOUND` | No webhook has this name |
| `413` `CRN-WEBHOOK-TOO-LARGE` | The body is over `hook.MaxBodySize` (1 MiB by default); Cronlyn stops reading at the limit |
| `401` `CRN-WEBHOOK-SIGNATURE` | The signature is missing or wrong, the Standard Webhooks timestamp is more than 5 minutes away, the API key is missing or unknown, or the `Verify` rule returned `false` |
| `403` `CRN-FORBIDDEN` | The API key lacks `jobs:write`, or an `Authorize` rule refuses the job |
| `400` `CRN-INVALID-REQUEST` | The body is not JSON, or does not fit the payload type |
| `200 {"ignored": true}` | `Map` returned `null` |
| `202 {"jobId": "..."}` | The job is enqueued, or was already enqueued for this delivery id |

Errors are ProblemDetails, as in the [HTTP API](api.md#errors). The audit log records each enqueue with the source `webhook` and the action `schedule_job`: the actor is the API key's caller (`api-key:<name>`) under `RequireApiKey`, and `webhook:<name>` otherwise. An API key refused with `403` is audited too.

### Rate limiting and hosts

`MapCronlynWebhooks` returns an `IEndpointConventionBuilder`, like the other `MapCronlyn*` methods, so ASP.NET Core's endpoint conventions apply to every webhook:

```csharp
using Microsoft.AspNetCore.RateLimiting;

builder.Services.AddRateLimiter(o => o.AddFixedWindowLimiter("webhooks", w => { w.PermitLimit = 100; w.Window = TimeSpan.FromSeconds(1); }));

app.UseRateLimiter();
app.MapCronlynWebhooks().RequireRateLimiting("webhooks").RequireHost("hooks.example.com");
```

### Webhook startup checks

A misconfigured webhook throws a `CronlynException` `CRN-INVALID-REQUEST` from `AddCronlyn(...)`, when the services are configured. It is thrown when:

- a webhook has no verifier, or more than one; the error names the webhook and the job;
- two jobs use the same webhook name; the error names the webhook and both jobs;
- the secret of `VerifyStandardWebhooks` is not a base64 key: the error names the webhook, never the secret.

`app.MapCronlynWebhooks()` without `cronlyn.AddApi()` throws an `InvalidOperationException` that says which call is missing.

## Trigger a job by polling

Most enterprise systems cannot call a webhook: an ERP, a helpdesk or CRM API, a database table, a mailbox, an SFTP server. Someone has to go and read what is new. With `RunOnPoll`, you write that read and Cronlyn keeps the state:

```csharp
cronlyn.AddSyncTicketJob(job =>                          // IJob<Ticket>
    job.RunOnPoll(TimeSpan.FromMinutes(1), async (poll, ct) =>
    {
        var tickets = await poll.Services.GetRequiredService<IHelpdesk>().UpdatedSinceAsync(poll.Cursor, ct);
        poll.Cursor = tickets.LastOrDefault()?.UpdatedAt.ToString("O") ?? poll.Cursor;   // saved once all items are enqueued
        return tickets.Select(t => new PollItem<Ticket>($"{t.Id}:{t.Version}", t));
    }));
```

Every minute, the poll reads the tickets updated since the last one it saw, and Cronlyn enqueues one `sync-ticket` job per ticket, with the ticket as its payload.

`job.RunOnPoll(every, poll)` takes:

- `every`, the time between two polls: at least 1 second, or the [startup](#poll-startup-checks) fails;
- `poll`, your read. It gets a `PollContext` and returns a `PollItem<TPayload>(Key, Payload)` per item to enqueue.

A `PollContext` has:

| Member | What it is |
| --- | --- |
| `Cursor` | The string the previous poll left in it; `null` on the very first poll. Set it to where the next poll should start reading |
| `Services` | The poll execution's own scope: resolve your API client, `DbContext` or SDK from it. It is disposed after the poll |

### The cursor

The cursor is yours to shape: a timestamp, a `rowversion`, an IMAP UID, a page token. Cronlyn stores it, as a string, in the storage's key/value (`IJobStorage.SetValueAsync`, scope `cronlyn-poll`, key the job's name), so every node and every restart reads the same one. There is no table to add and no migration.

It is saved only once every item of the poll is enqueued. A poll that leaves `Cursor` as it got it, or sets it to `null`, keeps the saved one.

### Once per item

Each item's key becomes the job's [idempotency key](execution.md#idempotency-keys), so an item returned twice within the idempotency window (24 hours) gets one job, also when the same key comes twice in one poll. Put what makes the item new in its key: `T-1:3` and then `T-1:4`, the ticket's id and version, run the job twice, once per version.

The cursor is what stops an item from coming back after the window: a poll that reads from the cursor never sees it again. If your source returns it anyway after 24 hours, with the same key, it runs again.

An empty key fails the poll with `CRN-INVALID-REQUEST`, before anything is enqueued.

### When a poll fails

A poll that throws, or whose items the storage refuses, enqueues nothing and saves no cursor: the next poll reads the same items again from the same cursor, and their keys dedupe them. Nothing is lost and nothing runs twice.

The items of one poll are enqueued together (`IJobStorage.EnqueueBatchAsync`, in batches of 500): a refused batch stores none of its jobs.

### The poll job

The poll runs as the job `<job>:poll`, here `sync-ticket:poll`, from the recurring job of the same name. Like any recurring job:

- it is listed on the dashboard, in `IJobScheduler.QueryRecurringJobsAsync`, the MCP server and the HTTP API, with its interval;
- each occurrence runs on one node, however many nodes run the application;
- it can be [paused, resumed and triggered](scheduling.md#pause-resume-trigger). While it is paused nothing is read and the cursor stays: the next poll after the resume reads the whole backlog.

It runs in the job's queue, never retries (the next occurrence is the retry), skips an occurrence while the previous poll still runs, and does not count toward the job's concurrency limit. Its [run report](jobs.md#run-report) counts what it found: `3 items, 2 new jobs` when one of the three was already enqueued.

### Recipes

A table with an `updated_at` column, through EF Core:

```csharp
using System.Globalization;

cronlyn.AddSyncOrderJob(job =>                           // IJob<OrderChanged>
    job.RunOnPoll(TimeSpan.FromSeconds(30), async (poll, ct) =>
    {
        var since = poll.Cursor is { } c ? DateTimeOffset.Parse(c, CultureInfo.InvariantCulture) : DateTimeOffset.MinValue;
        var rows = await poll.Services.GetRequiredService<ShopDbContext>().Orders
            .Where(o => o.UpdatedAt > since).OrderBy(o => o.UpdatedAt).Take(1000).ToListAsync(ct);
        poll.Cursor = rows is [.., var last] ? last.UpdatedAt.ToString("O", CultureInfo.InvariantCulture) : poll.Cursor;
        return rows.Select(o => new PollItem<OrderChanged>($"{o.Id}:{o.UpdatedAt:O}", new OrderChanged(o.Id)));
    }));
```

A mailbox, with [MailKit](https://github.com/jstedfast/MailKit) and the message UID as cursor:

<!-- snippet: skip MailKit API -->
```csharp
job.RunOnPoll(TimeSpan.FromMinutes(2), async (poll, ct) =>
{
    using var imap = new ImapClient();
    await imap.ConnectAsync("imap.example.com", 993, SecureSocketOptions.SslOnConnect, ct);
    await imap.AuthenticateAsync(user, password, ct);
    await imap.Inbox.OpenAsync(FolderAccess.ReadOnly, ct);
    var last = poll.Cursor is { } c ? uint.Parse(c, CultureInfo.InvariantCulture) : 0;
    var uids = await imap.Inbox.SearchAsync(SearchQuery.Uids(new UniqueIdRange(new UniqueId(last + 1), UniqueId.MaxValue)), ct);
    poll.Cursor = uids.Count > 0 ? uids[^1].Id.ToString(CultureInfo.InvariantCulture) : poll.Cursor;
    return uids.Select(u => new PollItem<MailReceived>($"{imap.Inbox.UidValidity}:{u.Id}", new MailReceived(u.Id)));
});
```

An SFTP folder, with [SSH.NET](https://github.com/sshnet/SSH.NET), keyed by file name and modification time:

<!-- snippet: skip SSH.NET API -->
```csharp
job.RunOnPoll(TimeSpan.FromMinutes(5), async (poll, ct) =>
{
    using var sftp = new SftpClient("sftp.example.com", user, password);
    await sftp.ConnectAsync(ct);
    var files = new List<PollItem<FileArrived>>();
    await foreach (var file in sftp.ListDirectoryAsync("/outbox", ct))
    {
        if (file.IsRegularFile)
        {
            files.Add(new PollItem<FileArrived>($"{file.Name}:{file.LastWriteTimeUtc:O}", new FileArrived(file.FullName)));
        }
    }

    return files;
});
```

The SFTP poll keeps no cursor: the keys alone dedupe the files it lists again, within the idempotency window. Move or delete a file once its job has run, or it runs again after 24 hours.

### Poll startup checks

`job.RunOnPoll` with an interval under 1 second throws a `CronlynException` `CRN-INVALID-REQUEST` from `AddCronlyn(...)`, when the services are configured. The error names the job and the minimum interval.

## Trigger a job when a file lands

Partners and legacy systems still exchange files: an EDI drop, a nightly CSV export, a scanner's PDFs on a share. `RunOnFiles` runs one job per file that lands in a folder, once the file is complete, once across nodes, with the same path on every attempt and replay:

```csharp
cronlyn.AddParseInvoicesJob(job =>                       // IJob<IncomingFile, InvoiceBatch>
    job.RunOnFiles("/mnt/edi/inbox", "*.csv", files => files.AfterSuccess = AfterFile.Move));   // Move (default) or Delete

[CronlynJob("parse-invoices")]
public sealed class ParseInvoices : IJob<IncomingFile, InvoiceBatch>
{
    public async Task<InvoiceBatch> ExecuteAsync(IncomingFile file, JobContext context, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(file.FullPath);   // the same path on every attempt and replay
        return await InvoiceBatch.ReadAsync(stream, cancellationToken);
    }
}
```

`job.RunOnFiles(folder, pattern, configure)` exists only on a job whose payload is an `IncomingFile`: on any other job, the compiler refuses it. It takes:

- `folder`, the inbox. It must exist when the node [starts](#file-trigger-startup-checks), and Cronlyn must be able to write to it;
- `pattern`, the file names to take, `*` by default. It is matched as `Directory.EnumerateFiles` matches it: `*` for any characters, `?` for one;
- `configure`, which sets the `FileTriggerOptions`:

| Option | What it does | Default |
| --- | --- | --- |
| `Every` | The time between two scans of the folder (at least 1 second) | 30 seconds |
| `AfterSuccess` | `AfterFile.Move` moves the file to `DoneFolder` once its job succeeds; `AfterFile.Delete` deletes it | `AfterFile.Move` |
| `DoneFolder` | Where succeeded files go | `<folder>/done` |

The job's payload, an `IncomingFile`, has:

| Member | What it is |
| --- | --- |
| `FullPath` | Where the file is now, under `<folder>/.cronlyn/work`: open it from there |
| `Name` | The file's name in the inbox, such as `invoices-001.csv` |
| `Length` | Its length in bytes when it was taken |
| `LastWriteTime` | Its last write time when it was taken |

`RunOnFiles` is a [poll](#trigger-a-job-by-polling): the scans run as the job `<job>:poll`, here `parse-invoices:poll`, listed, paused and triggered like any recurring job. It combines with the job's other triggers and with [`SendResultTo`](#send-a-jobs-result).

### Only complete files

A file is taken once it stops changing: the same length and last write time on two scans in a row. A file still being written, by a slow upload or a copy over the network, waits for the next scan. Only the files at the top of the folder are scanned, never its subfolders, and names that start with `.` are ignored, so an uploader that writes `.invoices-001.csv` and renames it when done is never read half-written.

The previous scan's sightings are the poll's [cursor](#the-cursor), in the storage: a restart or another node carries on from them.

### Once per file, on any number of nodes

A complete file is renamed into `<folder>/.cronlyn/work/`, under a name of its own, before its job is enqueued. The rename is atomic, since `work` is a subfolder of the inbox, on the same volume: when two nodes scan at the same time, only one rename succeeds, and only that node enqueues the job. The job carries the tag `cronlyn.file`, the id of the claim (the start of the file's name in `work`).

The job's `IncomingFile.FullPath` points into `work`, and the file stays there through every retry and every replay.

If the node stops between the rename and the enqueue, the file waits in `work` without a job: each scan enqueues a job for every file in `work` that never had one, so it runs after the restart. The poll's cursor remembers each claim that got a job, so a file whose job is deleted later, by hand or by [retention](storage-and-clustering.md#retention), never runs again by itself.

### After the job

- **It succeeds:** the file moves to `DoneFolder` (a `done` folder on another volume works too: the file is copied, then deleted), or is deleted with `AfterFile.Delete`. When `done` already holds a file of the same name, the moved one gets the claim's id before its extension: `invoices-001-<id>.csv`. A move or delete that fails logs `FileNotMoved` (warning) and leaves the file in `work`, where it stays until you move or delete it: it never runs again, even once retention deletes its job.
- **It fails:** the file stays in `work`, at the path in the job's payload, while the job retries. Once it is dead-lettered, [replay](execution.md#dead-letter-and-replay) it after a fix: the replay reads the same file, and moves it on success.
- **It is cancelled, expires or is skipped:** the file stays in `work`, where `RetryAsync` finds it, and never runs again by itself, even once retention deletes the job.
- **To give up on a file**, delete it from `work` (and its job, if you like). Deleting the job alone leaves the file in `work`, where it never runs again. To run a file again whose job is gone, move it back into the inbox under its own name, without the claim's id: it is a new file.

A file dropped again under the same name, once the first one has left the inbox, is a new file: it runs again.

### Folders and permissions

The inbox can be a local folder, a mounted SMB or NFS share, or a volume of a container: Cronlyn lists it on a timer and never relies on file system events, which network shares and containers do not always deliver.

Every node that runs the job needs to read, rename and delete in the inbox, and to create `.cronlyn/work` and `done` in it. A scan that cannot write to it dead-letters its `<job>:poll` execution with `CRN-INVALID-REQUEST`, naming the folder; the next scan tries again.

For a remote source, SFTP or S3, write a [poll](#recipes) instead.

### File trigger startup checks

A node fails to start with a `CronlynException` `CRN-INVALID-REQUEST` when the folder of a `RunOnFiles` job does not exist. The error names the folder and the job. A client application (`AddCronlynClient`) runs no scan and checks nothing.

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

Remote callers can move a pending delivery (`runAt` of `update_job` or `PATCH /v1/jobs/{id}`) but never change its payload: `<job>:send` is not an [exposed job type](mcp.md#exposed-job-types), so a new payload is refused with `CRN-JOB-NOT-EXPOSED`, and the target only ever receives the result the job returned, signed with your secret.

To find the delivery of one execution, filter on its tag: `JobFilter.Tags = { ["cronlyn.source-job"] = id }`, or `/cronlyn?tag=cronlyn.source-job:<id>` in the dashboard. Keys starting with `cronlyn.` are reserved, so only Cronlyn sets that tag.

### What the target answers

| Answer | Outcome |
| --- | --- |
| `2xx` | The delivery succeeds |
| `408`, `429`, `5xx`, a network error, or no answer within the timeout | A failed attempt: retried with the job's [retry policy](execution.md#retries) attempts and delays, whatever its `DoNotRetry` exceptions; a `Retry-After` header (seconds or a date) replaces the policy's delay, up to 1 hour (a longer one waits 1 hour), and the attempt still counts |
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
