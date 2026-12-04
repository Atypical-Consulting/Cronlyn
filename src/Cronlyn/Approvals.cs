using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cronlyn.Storage;

namespace Cronlyn;

/// <summary>Where an approval request stands.</summary>
public enum ApprovalState
{
    /// <summary>Waiting for a decision.</summary>
    Pending,
    /// <summary>An approver approved it.</summary>
    Approved,
    /// <summary>An approver rejected it.</summary>
    Rejected,
    /// <summary>Its timeout ran out with no answer.</summary>
    Expired,
}

/// <summary>A request for a human decision: a workflow's approval step (v2) or an agent's destructive MCP call (v2).</summary>
public sealed record ApprovalRequest
{
    /// <summary>The request's id, a sequence number shared across nodes.</summary>
    public required long Id { get; init; }

    /// <summary><c>workflow</c> or <c>mcp</c>.</summary>
    public required string Source { get; init; }

    /// <summary>The workflow name, or the agent's authenticated identity.</summary>
    public required string RequestedBy { get; init; }

    /// <summary>What needs approving: a workflow step name (<c>await-approval</c>) or an MCP tool name (<c>delete_job</c>).</summary>
    public required string Action { get; init; }

    /// <summary>What the action applies to: a workflow id, a job id, a recurring job name.</summary>
    public string? Target { get; init; }

    /// <summary>Only a user in this role can decide.</summary>
    public string ApproverRole { get; init; } = ApprovalService.DefaultApproverRole;

    /// <summary>When the request was created.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the request expires with no answer; null: never.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Where the request stands.</summary>
    public ApprovalState State { get; init; }

    /// <summary>The identity of the user who approved or rejected it.</summary>
    public string? DecidedBy { get; init; }

    /// <summary>When it was approved, rejected or expired.</summary>
    public DateTimeOffset? DecidedAt { get; init; }

    /// <summary>The approver's comment, if any.</summary>
    public string? Comment { get; init; }

    /// <summary>Enqueued with <see cref="ResumePayload"/> once someone approves or rejects (a workflow resumes this way).</summary>
    public string? ResumeJobName { get; init; }

    /// <summary>The payload as JSON that <see cref="ResumeJobName"/> is enqueued with.</summary>
    public string? ResumePayload { get; init; }

    /// <summary>The request's page, relative to the dashboard's path: <c>approvals/{Id}</c>.</summary>
    public string Link => $"approvals/{Id}";
}

/// <summary>What <see cref="ApprovalService.RequestAsync"/> creates.</summary>
public sealed record NewApprovalRequest
{
    /// <summary><c>workflow</c> or <c>mcp</c>.</summary>
    public required string Source { get; init; }

    /// <summary>The workflow name, or the agent's authenticated identity.</summary>
    public required string RequestedBy { get; init; }

    /// <summary>What needs approving: a workflow step name or an MCP tool name.</summary>
    public required string Action { get; init; }

    /// <summary>What the action applies to: a workflow id, a job id, a recurring job name.</summary>
    public string? Target { get; init; }

    /// <summary>The role an approver needs; <see cref="ApprovalService.DefaultApproverRole"/> when null.</summary>
    public string? ApproverRole { get; init; }

    /// <summary>How long the request waits for an answer before it expires; null: never.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>The job enqueued with <see cref="ResumePayload"/> once someone approves or rejects.</summary>
    public string? ResumeJobName { get; init; }

    /// <summary>The payload as JSON for <see cref="ResumeJobName"/>.</summary>
    public string? ResumePayload { get; init; }
}

/// <summary>
/// Creates, lists and decides approval requests, stored through the storage SPI's key-value store. Used by <c>Cronlyn.Workflows</c>,
/// <c>Cronlyn.Mcp</c> and the dashboard's approval list. Register it with <c>services.TryAddScoped&lt;ApprovalService&gt;()</c>;
/// <c>AddWorkflow</c> and <c>AddMcp</c> do.
/// </summary>
public sealed class ApprovalService(IJobStorage storage, IJobScheduler jobs, TimeProvider clock, CronlynActor actor)
{
    /// <summary>The role an approver needs when the request names none.</summary>
    public const string DefaultApproverRole = "CronlynApprover";

    private const string Scope = "cronlyn:approvals";
    private const string SequenceCounter = "cronlyn:approvals:sequence";

    /// <summary>Creates a pending request and returns it with its id.</summary>
    public async Task<ApprovalRequest> RequestAsync(NewApprovalRequest request, CancellationToken cancellationToken = default)
    {
        var id = await storage.IncrementCounterAsync(SequenceCounter, 1, DateTimeOffset.MaxValue, cancellationToken);
        var now = clock.GetUtcNow();
        var approval = new ApprovalRequest
        {
            Id = id,
            Source = request.Source,
            RequestedBy = request.RequestedBy,
            Action = request.Action,
            Target = request.Target,
            ApproverRole = request.ApproverRole ?? DefaultApproverRole,
            CreatedAt = now,
            ExpiresAt = now + request.Timeout,
            State = ApprovalState.Pending,
            ResumeJobName = request.ResumeJobName,
            ResumePayload = request.ResumePayload,
        };
        await SaveAsync(approval, cancellationToken);
        return approval;
    }

    /// <summary>The request with id <paramref name="id"/>, or null when there is none.</summary>
    public async Task<ApprovalRequest?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        var json = await storage.GetValueAsync(Scope, Key(id), cancellationToken);
        return json is null ? null : JsonSerializer.Deserialize(json, ApprovalJsonContext.Default.ApprovalRequest);
    }

    /// <summary>The requests in <paramref name="state"/> (every state when null), newest first: what the dashboard's approval list shows.</summary>
    public async Task<IReadOnlyList<ApprovalRequest>> ListAsync(ApprovalState? state = ApprovalState.Pending, int limit = 50, CancellationToken cancellationToken = default)
    {
        // ponytail: scans every request ever created, newest first (the key-value SPI cannot list); add an SPI query if counts grow large.
        var last = await storage.IncrementCounterAsync(SequenceCounter, 0, DateTimeOffset.MaxValue, cancellationToken);
        var result = new List<ApprovalRequest>();
        for (var id = last; id > 0 && result.Count < limit; id--)
        {
            if (await GetAsync(id, cancellationToken) is { } approval && (state is null || approval.State == state))
            {
                result.Add(approval);
            }
        }

        return result;
    }

    /// <summary>Approves a pending request and enqueues its resume job. A request that is no longer pending is returned unchanged.</summary>
    /// <exception cref="CronlynException"><see cref="CronlynErrorCodes.ApprovalForbidden"/> when <paramref name="approver"/> is not in the request's approver role.</exception>
    public Task<ApprovalRequest> ApproveAsync(long id, ClaimsPrincipal approver, string? comment = null, CancellationToken cancellationToken = default)
        => DecideAsync(id, approver, ApprovalState.Approved, comment, cancellationToken);

    /// <summary>Rejects a pending request and enqueues its resume job. A request that is no longer pending is returned unchanged.</summary>
    public Task<ApprovalRequest> RejectAsync(long id, ClaimsPrincipal approver, string? comment = null, CancellationToken cancellationToken = default)
        => DecideAsync(id, approver, ApprovalState.Rejected, comment, cancellationToken);

    /// <summary>Expires a pending request whose timeout has run out, without enqueuing its resume job (the caller is the one resuming).</summary>
    public async Task<ApprovalRequest> ExpireAsync(long id, CancellationToken cancellationToken = default)
    {
        var approval = await GetRequiredAsync(id, cancellationToken);
        if (approval.State != ApprovalState.Pending || approval.ExpiresAt is not { } expiresAt || clock.GetUtcNow() < expiresAt)
        {
            return approval;
        }

        if (!await TryClaimAsync(id, cancellationToken))
        {
            return await GetRequiredAsync(id, cancellationToken);
        }

        approval = approval with { State = ApprovalState.Expired, DecidedAt = clock.GetUtcNow() };
        await SaveAsync(approval, cancellationToken);
        return approval;
    }

    private async Task<ApprovalRequest> DecideAsync(long id, ClaimsPrincipal approver, ApprovalState decision, string? comment, CancellationToken cancellationToken)
    {
        var approval = await GetRequiredAsync(id, cancellationToken);
        var name = approver.Identity?.Name ?? approver.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "anonymous";
        if (approver.Identity?.IsAuthenticated != true || !approver.IsInRole(approval.ApproverRole))
        {
            throw new CronlynException(
                CronlynErrorCodes.ApprovalForbidden,
                $"'{name}' cannot decide approval request {id}: it needs the role '{approval.ApproverRole}'.",
                $"Give the user the role '{approval.ApproverRole}', or ask someone who has it.");
        }

        if (approval.State != ApprovalState.Pending)
        {
            return approval;
        }

        if (approval.ExpiresAt is { } expiresAt && clock.GetUtcNow() >= expiresAt)
        {
            return await ExpireAsync(id, cancellationToken);
        }

        if (!await TryClaimAsync(id, cancellationToken))
        {
            return await GetRequiredAsync(id, cancellationToken);
        }

        var now = clock.GetUtcNow();
        approval = approval with { State = decision, DecidedBy = name, DecidedAt = now, Comment = comment };
        await SaveAsync(approval, cancellationToken);
        await storage.AppendAuditAsync(new AuditEntry
        {
            Timestamp = now,
            Actor = name,
            Source = actor.Source,
            Action = decision == ApprovalState.Approved ? "approve" : "reject",
            Target = id.ToString(CultureInfo.InvariantCulture),
            Arguments = comment is null ? null : JsonSerializer.Serialize(comment, ApprovalJsonContext.Default.String),
        }, cancellationToken);

        if (approval.ResumeJobName is { } resumeJob)
        {
            JsonElement? payload = approval.ResumePayload is null ? null : JsonDocument.Parse(approval.ResumePayload).RootElement;
            await jobs.EnqueueAsync(resumeJob, payload, cancellationToken: cancellationToken);
        }

        return approval;
    }

    /// <summary>The first decision wins, across nodes: the decision counter is atomic.</summary>
    private async Task<bool> TryClaimAsync(long id, CancellationToken cancellationToken)
        => await storage.IncrementCounterAsync($"{Scope}:{Key(id)}:decision", 1, DateTimeOffset.MaxValue, cancellationToken) == 1;

    private async Task<ApprovalRequest> GetRequiredAsync(long id, CancellationToken cancellationToken)
        => await GetAsync(id, cancellationToken) ?? throw new InvalidOperationException($"No approval request with id {id}.");

    private Task SaveAsync(ApprovalRequest approval, CancellationToken cancellationToken)
        => storage.SetValueAsync(Scope, Key(approval.Id), JsonSerializer.Serialize(approval, ApprovalJsonContext.Default.ApprovalRequest), null, cancellationToken);

    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);
}

[JsonSerializable(typeof(ApprovalRequest))]
[JsonSerializable(typeof(string))]
[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
internal sealed partial class ApprovalJsonContext : JsonSerializerContext;
