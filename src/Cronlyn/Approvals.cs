using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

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

/// <summary>A request for a human decision: a workflow's approval step or an agent's destructive MCP call.</summary>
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

    /// <summary>
    /// For an agent's MCP call, the call's arguments as canonical JSON (names in lower case, sorted, without <c>approvalRequestId</c> and
    /// <c>dryRun</c>): the approval is redeemed only by a call with exactly these arguments.
    /// </summary>
    public string? Arguments { get; init; }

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

    /// <summary>For an agent's MCP call, the call's arguments as canonical JSON; see <see cref="ApprovalRequest.Arguments"/>.</summary>
    public string? Arguments { get; init; }

    /// <summary>How long the request waits for an answer before it expires; null: never.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>The job enqueued with <see cref="ResumePayload"/> once someone approves or rejects.</summary>
    public string? ResumeJobName { get; init; }

    /// <summary>The payload as JSON for <see cref="ResumeJobName"/>.</summary>
    public string? ResumePayload { get; init; }
}

/// <summary>
/// Creates, lists and decides approval requests, stored through the storage SPI (<see cref="IJobStorage.SaveApprovalAsync"/>). Used by <c>Cronlyn.Workflows</c>,
/// <c>Cronlyn.Mcp</c> and the dashboard's approval list. Register it with <c>services.TryAddScoped&lt;ApprovalService&gt;()</c>;
/// <c>AddWorkflow</c> and <c>AddMcp</c> do. Deciding needs <c>approvals:decide</c> and the <c>Authorize</c> rules of <c>cronlyn.Security</c>.
/// </summary>
public sealed class ApprovalService
{
    private readonly IJobStorage _storage;
    private readonly IJobScheduler _jobs;
    private readonly TimeProvider _clock;
    private readonly CronlynActor _actor;
    private readonly CronlynAuthorization _authorization;
    private readonly JobRegistry _registry;

    internal ApprovalService(
        IJobStorage storage, IJobScheduler jobs, TimeProvider clock, CronlynActor actor, CronlynAuthorization authorization, JobRegistry registry)
        => (_storage, _jobs, _clock, _actor, _authorization, _registry) = (storage, jobs, clock, actor, authorization, registry);

    /// <summary>Builds it in a DI scope (<c>services.TryAddScoped(ApprovalService.Create)</c>): its constructor takes the internal storage.</summary>
    internal static ApprovalService Create(IServiceProvider services) => new(
        services.GetRequiredService<IJobStorage>(),
        services.GetRequiredService<IJobScheduler>(),
        services.GetRequiredService<TimeProvider>(),
        services.GetRequiredService<CronlynActor>(),
        services.GetRequiredService<CronlynAuthorization>(),
        services.GetRequiredService<JobRegistry>());

    /// <summary>The role that has <c>approvals:decide</c> while <c>cronlyn.Security</c> is not configured.</summary>
    public const string DefaultApproverRole = "CronlynApprover";

    private const string Scope = "cronlyn:approvals";
    private const string SequenceCounter = "cronlyn:approvals:sequence";

    /// <summary>Creates a pending request and returns it with its id.</summary>
    public async Task<ApprovalRequest> RequestAsync(NewApprovalRequest request, CancellationToken cancellationToken = default)
    {
        var id = await _storage.IncrementCounterAsync(SequenceCounter, 1, DateTimeOffset.MaxValue, cancellationToken);
        var now = _clock.GetUtcNow();
        var approval = new ApprovalRequest
        {
            Id = id,
            Source = request.Source,
            RequestedBy = request.RequestedBy,
            Action = request.Action,
            Target = request.Target,
            CreatedAt = now,
            ExpiresAt = now + request.Timeout,
            State = ApprovalState.Pending,
            ResumeJobName = request.ResumeJobName,
            ResumePayload = request.ResumePayload,
            Arguments = request.Arguments,
        };
        await SaveAsync(approval, cancellationToken);
        return approval;
    }

    /// <summary>The request with id <paramref name="id"/>, or null when there is none.</summary>
    public Task<ApprovalRequest?> GetAsync(long id, CancellationToken cancellationToken = default)
        => _storage.GetApprovalAsync(id, cancellationToken);

    /// <summary>
    /// A page of at most <paramref name="limit"/> requests in <paramref name="state"/> (every state when null), newest first; pass the page's
    /// <see cref="Page{T}.NextCursor"/> back as <paramref name="cursor"/> for the next page.
    /// </summary>
    /// <exception cref="CronlynException"><see cref="CronlynErrorCodes.InvalidRequest"/>: <paramref name="limit"/> is not between 1 and 500.</exception>
    public Task<Page<ApprovalRequest>> QueryAsync(ApprovalState? state = null, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default)
        => limit is < 1 or > 500
            ? throw new CronlynException(CronlynErrorCodes.InvalidRequest, $"The limit must be between 1 and 500; it is {limit}.", "Pass a limit between 1 and 500, and follow NextCursor for the next pages.")
            : _storage.QueryApprovalsAsync(new ApprovalQuery { State = state, Cursor = cursor, Limit = limit }, cancellationToken);

    /// <summary>Approves a pending request and enqueues its resume job. A request that is no longer pending is returned unchanged.</summary>
    /// <exception cref="CronlynException"><see cref="CronlynErrorCodes.ApprovalForbidden"/> when <paramref name="approver"/> may not decide it (audited).</exception>
    public Task<ApprovalRequest> ApproveAsync(long id, ClaimsPrincipal approver, string? comment = null, CancellationToken cancellationToken = default)
        => DecideAsync(id, approver, ApprovalState.Approved, comment, cancellationToken);

    /// <summary>Rejects a pending request and enqueues its resume job. A request that is no longer pending is returned unchanged.</summary>
    public Task<ApprovalRequest> RejectAsync(long id, ClaimsPrincipal approver, string? comment = null, CancellationToken cancellationToken = default)
        => DecideAsync(id, approver, ApprovalState.Rejected, comment, cancellationToken);

    /// <summary>Expires a pending request whose timeout has run out, without enqueuing its resume job (the caller is the one resuming).</summary>
    public async Task<ApprovalRequest> ExpireAsync(long id, CancellationToken cancellationToken = default)
    {
        var approval = await GetRequiredAsync(id, cancellationToken);
        if (approval.State != ApprovalState.Pending || approval.ExpiresAt is not { } expiresAt || _clock.GetUtcNow() < expiresAt)
        {
            return approval;
        }

        if (!await TryClaimAsync(id, cancellationToken))
        {
            return await GetRequiredAsync(id, cancellationToken);
        }

        approval = approval with { State = ApprovalState.Expired, DecidedAt = _clock.GetUtcNow() };
        await SaveAsync(approval, cancellationToken);
        return approval;
    }

    private async Task<ApprovalRequest> DecideAsync(long id, ClaimsPrincipal approver, ApprovalState decision, string? comment, CancellationToken cancellationToken)
    {
        var approval = await GetRequiredAsync(id, cancellationToken);
        var name = approver.Identity?.Name ?? approver.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "anonymous";
        var action = decision == ApprovalState.Approved ? CronlynAction.Approve : CronlynAction.Reject;
        var target = await JobTargets.OfApprovalAsync(approval, _storage, _registry, cancellationToken);
        var ownRequest = action == CronlynAction.Approve && IsRequester(approver, approval);
        if (ownRequest || !_authorization.IsAllowed(approver, action, target))
        {
            var refusal = ownRequest
                ? new CronlynException(
                    CronlynErrorCodes.ApprovalForbidden,
                    $"'{name}' cannot approve approval request {id}: it asked for it, and a request needs a second person (four-eyes).",
                    "Ask another user with the permission 'approvals:decide' to approve it.")
                : new CronlynException(
                    CronlynErrorCodes.ApprovalForbidden,
                    _authorization.GetPermissions(approver).HasFlag(CronlynPermissions.ApprovalsDecide)
                        ? $"'{name}' cannot decide approval request {id}: an Authorize rule refuses it on '{target.Name}'."
                        : $"'{name}' cannot decide approval request {id}: it needs the permission 'approvals:decide'.",
                    _authorization.IsConfigured
                        ? "Map one of the user's roles, scopes or claims to CronlynPermissions.ApprovalsDecide in cronlyn.AddSecurity(...), or ask someone who has it."
                        : $"Give the user the role '{DefaultApproverRole}', or configure cronlyn.AddSecurity(...).");
            await _storage.AppendAuditAsync(new AuditEntry
            {
                Timestamp = _clock.GetUtcNow(),
                Actor = name,
                Source = _actor.Source,
                Action = action == CronlynAction.Approve ? "approve" : "reject",
                Target = id.ToString(CultureInfo.InvariantCulture),
                Result = $"{refusal.Code}: {refusal.Message}",
                Succeeded = false,
            }, cancellationToken);
            throw refusal;
        }

        if (approval.State != ApprovalState.Pending)
        {
            return approval;
        }

        if (approval.ExpiresAt is { } expiresAt && _clock.GetUtcNow() >= expiresAt)
        {
            return await ExpireAsync(id, cancellationToken);
        }

        if (!await TryClaimAsync(id, cancellationToken))
        {
            return await GetRequiredAsync(id, cancellationToken);
        }

        var now = _clock.GetUtcNow();
        approval = approval with { State = decision, DecidedBy = name, DecidedAt = now, Comment = comment };
        await SaveAsync(approval, cancellationToken);
        await _storage.AppendAuditAsync(new AuditEntry
        {
            Timestamp = now,
            Actor = name,
            Source = _actor.Source,
            Action = decision == ApprovalState.Approved ? "approve" : "reject",
            Target = id.ToString(CultureInfo.InvariantCulture),
            Arguments = comment is null ? null : JsonSerializer.Serialize(comment, ApprovalJsonContext.Default.String),
        }, cancellationToken);

        if (approval.ResumeJobName is { } resumeJob)
        {
            JsonElement? payload = approval.ResumePayload is null ? null : JsonElement.Parse(approval.ResumePayload);
            await _jobs.EnqueueAsync(resumeJob, payload, cancellationToken: cancellationToken);
        }

        return approval;
    }

    /// <summary>Four-eyes: the identity that asked (the agent's, or a user's of the same name) never approves its own request.</summary>
    private static bool IsRequester(ClaimsPrincipal approver, ApprovalRequest approval)
        => new[] { approver.Identity?.Name, approver.FindFirst(ClaimTypes.NameIdentifier)?.Value }
            .Any(n => n is not null && string.Equals(n, approval.RequestedBy, StringComparison.OrdinalIgnoreCase));

    /// <summary>The first decision wins, across nodes: the decision counter is atomic.</summary>
    private async Task<bool> TryClaimAsync(long id, CancellationToken cancellationToken)
        => await _storage.IncrementCounterAsync($"{Scope}:{Key(id)}:decision", 1, DateTimeOffset.MaxValue, cancellationToken) == 1;

    private async Task<ApprovalRequest> GetRequiredAsync(long id, CancellationToken cancellationToken)
        => await GetAsync(id, cancellationToken) ?? throw new InvalidOperationException($"No approval request with id {id}.");

    private Task SaveAsync(ApprovalRequest approval, CancellationToken cancellationToken) => _storage.SaveApprovalAsync(approval, cancellationToken);

    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);
}

[JsonSerializable(typeof(string))]
[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
internal sealed partial class ApprovalJsonContext : JsonSerializerContext;
