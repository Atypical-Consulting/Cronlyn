using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Cronlyn.Engine;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cronlyn.Remote;

/// <summary>
/// <see cref="IJobScheduler"/> over another application's Cronlyn HTTP API (<c>cronlyn.UseApi</c>): each call is a request, and the server's
/// errors come back as <see cref="CronlynException"/> with their code and fix. A call held for approval throws
/// <see cref="CronlynErrorCodes.ApprovalRequired"/> with its <see cref="CronlynException.ApprovalRequestId"/>; over the change cap, it throws
/// <see cref="CronlynErrorCodes.RateLimited"/> and does not retry.
/// </summary>
internal sealed class HttpJobScheduler(HttpClient http, Uri api, string? apiKey, JobRegistry registry, TimeProvider clock) : IJobScheduler
{
    private const int LongestWait = 60;

    private static RemoteJson Json => RemoteJson.Default;

    // ---------------------------------------------------------------- enqueue

    public Task<JobId> EnqueueAsync<TJob>(object payload, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class
    {
        var definition = registry.Get<TJob>();
        return ScheduleAsync(definition.Name, definition.SerializePayload(payload), null, options, cancellationToken);
    }

    public Task<JobId> EnqueueAsync<TJob>(EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob
        => ScheduleAsync(registry.Get<TJob>().Name, null, null, options, cancellationToken);

    public Task<JobId> EnqueueAsync(string jobName, JsonElement? payload = null, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        => ScheduleAsync(jobName, payload?.GetRawText(), null, options, cancellationToken);

    public Task<JobId> ScheduleAsync<TJob>(object payload, TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class
        => ScheduleAsync<TJob>(payload, clock.GetUtcNow() + delay, options, cancellationToken);

    public Task<JobId> ScheduleAsync<TJob>(object payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class
    {
        var definition = registry.Get<TJob>();
        return ScheduleAsync(definition.Name, definition.SerializePayload(payload), runAt, options, cancellationToken);
    }

    public Task<JobId> ScheduleAsync(string jobName, JsonElement? payload, DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        => ScheduleAsync(jobName, payload?.GetRawText(), runAt, options, cancellationToken);

    public Task<JobId> ScheduleAsync<TJob>(TimeSpan delay, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob
        => ScheduleAsync(registry.Get<TJob>().Name, null, clock.GetUtcNow() + delay, options, cancellationToken);

    public Task<JobId> ScheduleAsync<TJob>(DateTimeOffset runAt, EnqueueOptions? options = null, CancellationToken cancellationToken = default)
        where TJob : class, IJob
        => ScheduleAsync(registry.Get<TJob>().Name, null, runAt, options, cancellationToken);

    private async Task<JobId> ScheduleAsync(string jobName, string? payload, DateTimeOffset? runAt, EnqueueOptions? options, CancellationToken cancellationToken)
    {
        var result = await SendAsync(HttpMethod.Post, "jobs", Job(jobName, payload, runAt, options), Json.ScheduleJobResult, cancellationToken);
        return Id(result!.JobId!);
    }

    /// <summary><c>POST /v1/jobs/batch</c>: the whole batch in one request, stored all or none by the server.</summary>
    public async Task<IReadOnlyList<JobId>> EnqueueManyAsync(IReadOnlyList<JobRequest> jobs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var items = new JsonArray();
        foreach (var job in jobs)
        {
            ArgumentNullException.ThrowIfNull(job, nameof(jobs));
            var (name, payload) = job.Resolve(registry);
            items.Add((JsonNode)Job(name, payload, job.RunAt, job.Options));
        }

        var result = await SendAsync(HttpMethod.Post, "jobs/batch", new JsonObject { ["jobs"] = items }, Json.ScheduleJobsResult, cancellationToken);
        return [.. result!.Jobs.Select(j => Id(j.Id!))];
    }

    /// <summary>The body of <c>POST /v1/jobs</c>, also one item of <c>POST /v1/jobs/batch</c>.</summary>
    private static JsonObject Job(string jobName, string? payload, DateTimeOffset? runAt, EnqueueOptions? options)
    {
        var body = new JsonObject { ["jobName"] = jobName };
        Add(body, "payload", payload is null ? null : JsonNode.Parse(payload));
        Add(body, "runAt", runAt);
        Add(body, "idempotencyKey", options?.IdempotencyKey);
        Add(body, "queue", options?.Queue);
        Add(body, "tenant", options?.Tenant);
        Add(body, "timeToLive", options?.TimeToLive?.ToString("c", CultureInfo.InvariantCulture));
        if (options?.Debounce == true)
        {
            body["debounce"] = true;
        }

        Add(body, "tags", Tags(options?.Tags));
        return body;
    }

    // ---------------------------------------------------------------- recurring jobs

    public Task<RecurringJobChange> AddOrUpdateRecurringAsync<TJob>(
        string recurringJobName, RecurringSchedule schedule, object? payload = null, CancellationToken cancellationToken = default)
        where TJob : class
    {
        var definition = registry.Get<TJob>();
        return SaveRecurringAsync(recurringJobName, definition.Name, schedule, payload is null ? null : definition.SerializePayload(payload), cancellationToken);
    }

    public Task<RecurringJobChange> AddOrUpdateRecurringAsync(
        string recurringJobName, string jobName, RecurringSchedule schedule, JsonElement? payload = null, CancellationToken cancellationToken = default)
        => SaveRecurringAsync(recurringJobName, jobName, schedule, payload?.GetRawText(), cancellationToken);

    /// <summary><c>PUT /v1/recurring-jobs/{name}</c>: 201 when created, 200 with <c>updated</c> or <c>unchanged</c> otherwise.</summary>
    private async Task<RecurringJobChange> SaveRecurringAsync(string name, string jobName, RecurringSchedule schedule, string? payload, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(schedule);
        var body = new JsonObject { ["jobName"] = jobName, ["schedule"] = JsonNode.Parse(ScheduleMath.ToJson(schedule)) };
        Add(body, "payload", payload is null ? null : JsonNode.Parse(payload));
        var result = await SendAsync(HttpMethod.Put, $"recurring-jobs/{Escape(name)}", body, Json.ScheduleJobResult, cancellationToken);
        return Enum.Parse<RecurringJobChange>(result!.Change!, ignoreCase: true);
    }

    public async Task<bool> RemoveRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default)
        => await OrNullAsync(SendAsync(HttpMethod.Delete, $"recurring-jobs/{Escape(recurringJobName)}", null, Json.ActionResult, cancellationToken)) is not null;

    public async Task<RecurringJob?> GetRecurringJobAsync(string recurringJobName, CancellationToken cancellationToken = default)
        => await OrNullAsync(SendAsync(HttpMethod.Get, $"recurring-jobs/{Escape(recurringJobName)}", null, Json.RecurringJobInfo, cancellationToken)) is { } info
            ? Recurring(info)
            : null;

    public async Task<Page<RecurringJob>> QueryRecurringJobsAsync(string? jobName = null, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > JobScheduler.MaxPage)
        {
            // As a node answers, rather than the page the server would clamp it to.
            throw new CronlynException(
                CronlynErrorCodes.InvalidRequest,
                $"The limit must be between 1 and {JobScheduler.MaxPage}; it is {limit}.",
                $"Pass a limit between 1 and {JobScheduler.MaxPage}, and follow NextCursor for the next pages.");
        }

        var query = new StringBuilder("recurring-jobs?limit=").Append(limit.ToString(CultureInfo.InvariantCulture));
        if (jobName is not null)
        {
            query.Append("&jobName=").Append(Uri.EscapeDataString(jobName));
        }

        if (cursor is not null)
        {
            query.Append("&cursor=").Append(Uri.EscapeDataString(cursor));
        }

        var page = (await SendAsync(HttpMethod.Get, query.ToString(), null, Json.RecurringJobList, cancellationToken))!;
        return new Page<RecurringJob>([.. page.Items.Select(Recurring)], page.NextCursor);
    }

    private static RecurringJob Recurring(RecurringJobInfo r) => new()
    {
        Name = r.Name,
        JobName = r.JobName,
        Schedule = r.Schedule,
        Payload = r.Payload,
        Source = r.Source,
        IsPaused = r.IsPaused,
        PauseReason = r.PauseReason,
        PausedBy = r.PausedBy,
        PausedAt = r.PausedAt,
        CreatedAt = r.CreatedAt,
        LastOccurrence = r.LastOccurrence,
        NextDueAt = r.NextDueAt,
        OccurrenceCount = r.OccurrenceCount,
        UpdatedAt = r.UpdatedAt,
        UpdatedBy = r.UpdatedBy,
    };

    public Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(
        string recurringJobName, string jobName, RecurringSchedule schedule, int count = 5, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return PreviewAsync(
            recurringJobName, new JsonObject { ["jobName"] = jobName, ["schedule"] = JsonNode.Parse(ScheduleMath.ToJson(schedule)), ["count"] = count }, cancellationToken);
    }

    public Task<IReadOnlyList<DateTimeOffset>> GetNextOccurrencesAsync(string recurringJobName, int count = 5, CancellationToken cancellationToken = default)
        => PreviewAsync(recurringJobName, new JsonObject { ["count"] = count }, cancellationToken);

    private async Task<IReadOnlyList<DateTimeOffset>> PreviewAsync(string name, JsonObject body, CancellationToken cancellationToken)
        => (await SendAsync(HttpMethod.Post, $"recurring-jobs/{Escape(name)}/preview", body, Json.RecurringPreview, cancellationToken))!.NextOccurrences;

    public Task PauseRecurringAsync(string recurringJobName, string? reason = null, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, $"recurring-jobs/{Escape(recurringJobName)}/pause", Reason(reason), Json.ActionResult, cancellationToken);

    public Task ResumeRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, $"recurring-jobs/{Escape(recurringJobName)}/resume", [], Json.ActionResult, cancellationToken);

    public async Task<JobId> TriggerRecurringAsync(string recurringJobName, CancellationToken cancellationToken = default)
        => Id((await SendAsync(HttpMethod.Post, $"recurring-jobs/{Escape(recurringJobName)}/trigger", [], Json.TriggerJobResult, cancellationToken))!.JobId!);

    public async Task<BackfillResult> BackfillAsync(string recurringJobName, DateTimeOffset first, DateTimeOffset last, bool dryRun = false, CancellationToken cancellationToken = default)
    {
        var result = await SendAsync(
            HttpMethod.Post, $"recurring-jobs/{Escape(recurringJobName)}/backfill", new JsonObject { ["from"] = first, ["to"] = last, ["dryRun"] = dryRun }, Json.BackfillJobResult, cancellationToken);
        return new BackfillResult(result!.Occurrences, result.Created);
    }

    // ---------------------------------------------------------------- diagnosis, queues, nodes, health

    public async Task<JobDiagnosis> DiagnoseAsync(string jobName, CancellationToken cancellationToken = default)
        => Diagnosis((await SendAsync(HttpMethod.Get, $"job-types/{Escape(jobName)}/diagnosis", null, Json.DiagnosisResult, cancellationToken))!);

    public async Task<JobDiagnosis?> DiagnoseAsync(JobId jobId, CancellationToken cancellationToken = default)
        => await OrNullAsync(SendAsync(HttpMethod.Get, $"jobs/{jobId}/diagnosis", null, Json.DiagnosisResult, cancellationToken)) is { } result ? Diagnosis(result) : null;

    private static JobDiagnosis Diagnosis(DiagnosisResult result) => new(
        result.JobName, result.JobId is { } id ? Id(id) : null, [.. result.Findings.Select(f => new DiagnosisFinding(Enum.Parse<DiagnosisCheck>(f.Check), f.Message))]);

    public Task PauseQueueAsync(string queue, string? reason = null, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, $"queues/{Escape(queue)}/pause", Reason(reason), Json.ActionResult, cancellationToken);

    public Task ResumeQueueAsync(string queue, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, $"queues/{Escape(queue)}/resume", [], Json.ActionResult, cancellationToken);

    public async Task<IReadOnlyList<QueueStatus>> GetQueuesAsync(CancellationToken cancellationToken = default)
        => [.. (await SendAsync(HttpMethod.Get, "queues", null, Json.QueueList, cancellationToken))!.Items.Select(q => new QueueStatus(q.Name, q.IsPaused, q.PauseReason, q.PausedBy, q.PausedAt))];

    public async Task<IReadOnlyList<NodeInfo>> GetNodesAsync(CancellationToken cancellationToken = default)
        => [.. (await SendAsync(HttpMethod.Get, "nodes", null, Json.NodeList, cancellationToken))!.Items.Select(n => new NodeInfo
        {
            NodeId = n.NodeId, Status = n.Status, Roles = n.Roles, Queues = n.Queues, StartedAt = n.StartedAt, LastHeartbeatAt = n.LastHeartbeatAt,
        })];

    public async Task<SchedulerHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        var health = (await SendAsync(HttpMethod.Get, "health", null, Json.HealthResult, cancellationToken))!;
        return new SchedulerHealth(Enum.Parse<HealthStatus>(health.Status), [.. health.Items.Select(i => new HealthItem(i.Kind, i.Target, i.Message, i.Count, i.At))]);
    }

    // ---------------------------------------------------------------- one job

    public async Task<bool> UpdateAsync(JobId jobId, DateTimeOffset? runAt = null, JsonElement? payload = null, CancellationToken cancellationToken = default)
    {
        JsonObject body = [];
        Add(body, "runAt", runAt);
        Add(body, "payload", payload is { } p ? JsonNode.Parse(p.GetRawText()) : null);
        return await IsDoneAsync(SendAsync(HttpMethod.Patch, $"jobs/{jobId}", body, Json.UpdateJobResult, cancellationToken));
    }

    public async Task<JobExecution?> WaitForCompletionAsync(JobId jobId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = clock.GetUtcNow() + timeout;
        while (true)
        {
            var left = deadline - clock.GetUtcNow();
            var wait = (int)Math.Clamp(Math.Ceiling(left.TotalSeconds), 0, LongestWait);
            var job = await OrNullAsync(SendAsync(HttpMethod.Get, $"jobs/{jobId}?wait={wait}", null, Json.JobDetails, cancellationToken));
            if (job is null || JobScheduler.IsFinished(job.State) || clock.GetUtcNow() >= deadline)
            {
                return job is null ? null : Execution(job);
            }
        }
    }

    public async Task<CancelResult> CancelAsync(JobId jobId, CancellationToken cancellationToken = default)
        => await OrNullAsync(SendAsync(HttpMethod.Post, $"jobs/{jobId}/cancel", [], Json.CancelJobResult, cancellationToken)) is { Result: { } result } ? result : CancelResult.NotFound;

    public Task<bool> RetryAsync(JobId jobId, CancellationToken cancellationToken = default)
        => IsDoneAsync(SendAsync(HttpMethod.Post, $"jobs/{jobId}/retry", [], Json.ActionResult, cancellationToken));

    public Task<bool> DeleteAsync(JobId jobId, CancellationToken cancellationToken = default)
        => IsDoneAsync(SendAsync(HttpMethod.Delete, $"jobs/{jobId}", null, Json.ActionResult, cancellationToken));

    public async Task<JobExecution?> GetJobAsync(JobId jobId, CancellationToken cancellationToken = default)
        => await OrNullAsync(SendAsync(HttpMethod.Get, $"jobs/{jobId}", null, Json.JobDetails, cancellationToken)) is { } job ? Execution(job) : null;

    private static JobExecution Execution(JobDetails job) => new()
    {
        Id = Id(job.Id),
        JobName = job.Name,
        State = job.State,
        Queue = job.Queue,
        Payload = job.Payload,
        CreatedAt = job.CreatedAt,
        DueAt = job.DueAt,
        StartedAt = job.StartedAt,
        FinishedAt = job.FinishedAt,
        Attempt = job.Attempt,
        ErrorCode = job.ErrorCode,
        Result = job.Result,
        RecurringJobName = job.RecurringJobName,
        NodeId = job.NodeId,
        Tags = job.Tags,
    };

    // ---------------------------------------------------------------- many jobs

    public Task<int> RetryManyAsync(JobFilter filter, CancellationToken cancellationToken = default) => BulkAsync("retry", filter, cancellationToken);

    public Task<int> CancelManyAsync(JobFilter filter, CancellationToken cancellationToken = default) => BulkAsync("cancel", filter, cancellationToken);

    public Task<int> DeleteManyAsync(JobFilter filter, CancellationToken cancellationToken = default) => BulkAsync("delete", filter, cancellationToken);

    /// <summary>Follows the bulk route's cursor to the end: the server changes 50 jobs per call.</summary>
    private async Task<int> BulkAsync(string action, JobFilter filter, CancellationToken cancellationToken)
    {
        var changed = 0;
        string? cursor = null;
        do
        {
            var body = Filter(filter);
            Add(body, "cursor", cursor);
            var page = (await SendAsync(HttpMethod.Post, $"jobs/{action}", body, Json.BulkResult, cancellationToken))!;
            changed += page.JobIds.Count;
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return changed;
    }

    public async Task<Page<JobExecution>> QueryJobsAsync(JobFilter filter, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default)
    {
        var query = new StringBuilder("jobs?limit=").Append(limit.ToString(CultureInfo.InvariantCulture));
        void Add(string name, string? value)
        {
            if (value is not null)
            {
                query.Append(CultureInfo.InvariantCulture, $"&{name}={Uri.EscapeDataString(value)}");
            }
        }

        Add("jobName", filter.JobName);
        Add("state", filter.State?.ToString());
        Add("queue", filter.Queue);
        Add("nodeId", filter.NodeId);
        Add("recurringJobName", filter.RecurringJobName);
        Add("createdAtOrAfter", filter.CreatedAtOrAfter?.ToString("O", CultureInfo.InvariantCulture));
        Add("createdBefore", filter.CreatedBefore?.ToString("O", CultureInfo.InvariantCulture));
        foreach (var (key, value) in filter.Tags ?? new Dictionary<string, string>(StringComparer.Ordinal))
        {
            Add("tag", $"{key}:{value}");
        }

        Add("cursor", cursor);

        var page = (await SendAsync(HttpMethod.Get, query.ToString(), null, Json.JobListPage, cancellationToken))!;
        // ponytail: a list item carries only what an agent needs, so each job is read in full; one request per job, bounded by the page size.
        var jobs = new List<JobExecution>(page.Items.Count);
        foreach (var item in page.Items)
        {
            if (await GetJobAsync(Id(item.Id), cancellationToken) is { } job)
            {
                jobs.Add(job);
            }
        }

        return new Page<JobExecution>(jobs, page.NextCursor);
    }

    private static JsonObject Filter(JobFilter filter)
    {
        JsonObject body = [];
        Add(body, "jobName", filter.JobName);
        Add(body, "state", filter.State?.ToString());
        Add(body, "queue", filter.Queue);
        Add(body, "nodeId", filter.NodeId);
        Add(body, "recurringJobName", filter.RecurringJobName);
        Add(body, "createdAtOrAfter", filter.CreatedAtOrAfter);
        Add(body, "createdBefore", filter.CreatedBefore);
        Add(body, "tags", Tags(filter.Tags));
        return body;
    }

    private static JsonObject? Tags(IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is not { Count: > 0 })
        {
            return null;
        }

        JsonObject body = [];
        foreach (var (key, value) in tags)
        {
            body[key] = value;
        }

        return body;
    }

    // ---------------------------------------------------------------- not over HTTP

    public Task WaitUntilIdleAsync(CancellationToken cancellationToken = default) => throw NotOverHttp(nameof(WaitUntilIdleAsync));

    public JobChain Chain() => throw NotOverHttp(nameof(Chain));

    public Task<IReadOnlyList<ThroughputBucket>> GetThroughputAsync(ThroughputRange range, CancellationToken cancellationToken = default)
        => throw NotOverHttp(nameof(GetThroughputAsync));

    private static NotSupportedException NotOverHttp(string member)
        => new($"{member} is not available over HTTP (cronlyn.UseApi): call it on a node, or in an application that uses the storage.");

    // ---------------------------------------------------------------- HTTP

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, JsonObject? body, JsonTypeInfo<T> answer, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(api, "v1/" + path));
        if (apiKey is not null)
        {
            request.Headers.Add("X-Api-Key", apiKey);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var response = await http.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
        {
            return await ReadAsync(response, answer, cancellationToken);
        }

        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            var held = await ReadAsync(response, Json.ApprovalRequired, cancellationToken);
            throw new CronlynException(
                CronlynErrorCodes.ApprovalRequired,
                held?.Message ?? "The server holds this call for approval; nothing changed.",
                "A person approves the request in the dashboard; held actions are best left to people, since IJobScheduler cannot repeat the call with the approval.")
            {
                ApprovalRequestId = held?.ApprovalRequestId,
            };
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new CronlynException(
                CronlynErrorCodes.Forbidden,
                $"The Cronlyn API at {api} refused the credentials (HTTP 401).",
                "Give UseApi a valid API key (api.ApiKey), or an HttpClient that authenticates (api.HttpClient).");
        }

        CronlynProblem? problem = null;
        try
        {
            problem = await ReadAsync(response, Json.CronlynProblem, cancellationToken);
        }
        catch (JsonException)
        {
            // Not a Cronlyn problem: reported below with the status.
        }

        throw problem is { Code.Length: > 0 }
            ? new CronlynException(problem.Code, problem.Detail, problem.Fix)
            : new HttpRequestException($"The Cronlyn API at {api} answered HTTP {(int)response.StatusCode} {response.ReasonPhrase}.", null, response.StatusCode);
    }

    /// <summary>The answer, or null when the job is not found.</summary>
    private static async Task<T?> OrNullAsync<T>(Task<T?> call) where T : class
    {
        try
        {
            return await call;
        }
        catch (CronlynException e) when (e.Code == CronlynErrorCodes.NotFound)
        {
            return null;
        }
    }

    /// <summary>True when the call changed the job; false when it is not found or not in a state the call applies to.</summary>
    private static async Task<bool> IsDoneAsync<T>(Task<T?> call)
    {
        try
        {
            await call;
            return true;
        }
        catch (CronlynException e) when (e.Code is CronlynErrorCodes.NotFound or CronlynErrorCodes.JobState)
        {
            return false;
        }
    }

    private static JsonObject Reason(string? reason) => reason is null ? [] : new JsonObject { ["reason"] = reason };

    private static void Add(JsonObject body, string name, JsonNode? value)
    {
        if (value is not null)
        {
            body[name] = value;
        }
    }

    private static void Add(JsonObject body, string name, string? value) => Add(body, name, value is null ? null : JsonValue.Create(value));

    private static void Add(JsonObject body, string name, DateTimeOffset? value) => Add(body, name, value is { } at ? JsonValue.Create(at) : null);

    private static string Escape(string segment) => Uri.EscapeDataString(segment);

    private static Task<T?> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> answer, CancellationToken cancellationToken)
        => System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync(response.Content, answer, cancellationToken);

    private static JobId Id(string id) => JobId.Parse(id, CultureInfo.InvariantCulture);
}
