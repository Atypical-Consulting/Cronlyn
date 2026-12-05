using System.Security.Claims;
using System.Text.Json;
using Cronlyn.Engine;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Remote;

/// <summary>
/// What every remote call goes through, on MCP (source <c>mcp</c>) and the HTTP API (source <c>api</c>): the actor, the permission, the
/// <c>Authorize</c> rules on the job it names, the change cap (shared by both surfaces), approvals (each surface redeems its own) and the
/// audit. The surfaces only differ in how they read the arguments and write the answer.
/// </summary>
internal static class RemoteGate
{
    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

    /// <summary>The caller's identity for the audit log: the user name, or <c>api-key:&lt;name&gt;</c> for a key.</summary>
    public static string CallerOf(ClaimsPrincipal user) => user.Identity?.Name ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "anonymous";

    /// <summary>The action an operation performs, for permissions, rules and approvals.</summary>
    public static CronlynAction ActionOf(string operation, IReadOnlyDictionary<string, JsonElement> arguments) => operation switch
    {
        OperationIds.ScheduleJob or OperationIds.ScheduleJobs or OperationIds.ScheduleRecurringJob => CronlynAction.Schedule,
        OperationIds.RemoveRecurringJob => CronlynAction.Unschedule,
        OperationIds.UpdateJob => CronlynAction.Update,
        OperationIds.RetryJob or OperationIds.RetryJobs => CronlynAction.Retry,
        OperationIds.CancelJob or OperationIds.CancelJobs => CronlynAction.Cancel,
        OperationIds.TriggerJob or OperationIds.BackfillJob => CronlynAction.Trigger,
        OperationIds.ResumeJob or OperationIds.ResumeQueue => CronlynAction.Resume,
        OperationIds.PauseJob or OperationIds.PauseQueue => Argument(arguments, "resume") is { ValueKind: JsonValueKind.True } ? CronlynAction.Resume : CronlynAction.Pause,
        OperationIds.DeleteJob or OperationIds.DeleteJobs => CronlynAction.Delete,
        OperationIds.Approve => CronlynAction.Approve,
        OperationIds.Reject => CronlynAction.Reject,
        _ => CronlynAction.Read,
    };

    /// <summary>
    /// The action a call performs: like <see cref="ActionOf"/>, except that a <c>schedule_job</c> with a schedule (or a
    /// <c>schedule_recurring_job</c>) changes the schedule (<see cref="CronlynAction.ChangeSchedule"/>) of a recurring job that exists, and
    /// creates one (<see cref="CronlynAction.Schedule"/>) otherwise.
    /// </summary>
    public static async Task<CronlynAction> ActionOfAsync(
        IServiceProvider services, string operation, IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken cancellationToken)
        => IsSchedule(operation) && RecurringJobName(arguments) is { } name
            && await services.GetRequiredService<IJobStorage>().GetRecurringJobAsync(name, cancellationToken) is not null
                ? CronlynAction.ChangeSchedule
                : ActionOf(operation, arguments);

    private static bool IsSchedule(string operation) => operation is OperationIds.ScheduleJob or OperationIds.ScheduleRecurringJob;

    /// <summary>
    /// The recurring job a schedule call names: <c>recurringJobName</c> (<c>schedule_job</c>) or <c>name</c> (<c>schedule_recurring_job</c>),
    /// else the job type's name; null without a schedule.
    /// </summary>
    private static string? RecurringJobName(IReadOnlyDictionary<string, JsonElement> arguments)
        => Argument(arguments, "schedule") is { ValueKind: JsonValueKind.Object }
            ? String(arguments, "recurringJobName") ?? String(arguments, "name") ?? String(arguments, "jobName")
            : null;

    /// <summary>The permission an operation needs: its action's, or <c>audit:read</c> for the audit log.</summary>
    public static CronlynPermissions PermissionOf(string operation, CronlynAction action)
        => operation == OperationIds.ListAudit ? CronlynPermissions.AuditRead : CronlynAuthorization.RequiredPermission(action);

    public static CronlynException Forbidden(string operation, CronlynPermissions permission, bool configured) => new(
        CronlynErrorCodes.Forbidden,
        $"'{operation}' needs the permission '{CronlynAuthorization.Name(permission)}', which this caller does not have.",
        configured
            ? $"Give the caller '{CronlynAuthorization.Name(permission)}': map one of its roles, scopes or claims, or its API key, to CronlynPermissions.{permission} in cronlyn.AddSecurity(...)."
            : $"Give the caller '{CronlynAuthorization.Name(permission)}': configure cronlyn.AddSecurity(...) and map one of its roles, scopes or claims, or an API key, to CronlynPermissions.{permission}.");

    public static CronlynException ForbiddenByRule(string operation, JobTarget target) => new(
        CronlynErrorCodes.Forbidden,
        // Names what the caller gave (the id, not the job's name it resolves to): a refusal must not reveal a job the caller may not see.
        $"'{operation}' is not allowed on '{target.Id?.ToString() ?? target.Name}' for this caller: an Authorize rule refuses it.",
        "Ask an operator whose rules allow it, or change the rule given to cronlyn.AddSecurity(s => s.Authorize(...)).");

    /// <summary>
    /// The job a call names, for the <c>Authorize</c> rules: <c>jobId</c> (an execution), <c>jobName</c> (a job type, with the recurring job a
    /// schedule call names), <c>name</c> (a recurring job)
    /// or <c>queue</c> (every job of a queue, named <c>*</c>). Null for the operations that work on many jobs (they filter each one) and for a
    /// job id that does not exist (the operation reports it).
    /// </summary>
    public static async Task<JobTarget?> TargetAsync(
        IServiceProvider services, string operation, IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken cancellationToken)
    {
        if (operation is OperationIds.ListJobs or OperationIds.ListApprovals or OperationIds.ListJobTypes or OperationIds.ListQueues or OperationIds.ListNodes
            or OperationIds.GetHealth or OperationIds.ListAudit or OperationIds.Approve or OperationIds.Reject or OperationIds.ListRecurringJobs
            or OperationIds.StreamEvents || OperationIds.IsBulk(operation))
        {
            return null;
        }

        if (operation is OperationIds.PauseQueue or OperationIds.ResumeQueue)
        {
            return String(arguments, "queue") is { } queue ? new JobTarget(JobTargets.AnyJob, queue) : null;
        }

        var storage = services.GetRequiredService<IJobStorage>();
        if (String(arguments, "jobId") is { } jobId)
        {
            return JobId.TryParse(jobId, out var id) && await storage.GetJobAsync(id, cancellationToken) is { } job ? JobTargets.Of(job) : null;
        }

        var registry = services.GetRequiredService<JobRegistry>();
        if (String(arguments, "jobName") is { } jobName)
        {
            var target = await JobTargets.OfNameAsync(jobName, storage, registry, cancellationToken);
            return IsSchedule(operation) && RecurringJobName(arguments) is { } recurringJobName
                ? target with { RecurringJobName = recurringJobName }
                : target;
        }

        // name: a recurring job; the rules see its job type and its name.
        if (String(arguments, "name") is not { } name)
        {
            return null;
        }

        return await storage.GetRecurringJobAsync(name, cancellationToken) is { } recurring
            ? await JobTargets.OfNameAsync(recurring.JobName, storage, registry, cancellationToken) with { RecurringJobName = name }
            : await JobTargets.OfNameAsync(name, storage, registry, cancellationToken);
    }

    /// <summary>The value of the argument that names the target, for the audit log and approvals.</summary>
    public static string? Target(IReadOnlyDictionary<string, JsonElement> arguments)
        => TargetArguments.Select(k => String(arguments, k)).FirstOrDefault(v => v is not null);

    // A recurring job's name comes before its job type's (schedule_recurring_job has both).
    private static readonly string[] TargetArguments = ["jobId", "name", "jobName", "queue"];

    /// <summary>How many changes a call may make: one, or a bulk call's <c>limit</c> (1 to 50, 50 by default).</summary>
    public static int ChangesOf(string operation, IReadOnlyDictionary<string, JsonElement> arguments)
        => !OperationIds.IsBulk(operation) ? 1
            : Argument(arguments, "limit") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var limit) ? Math.Clamp(limit, 1, RemoteOperations.PageSize)
            : RemoteOperations.PageSize;

    /// <summary>
    /// Counts <paramref name="changes"/> of the caller in the current minute, across MCP and the HTTP API, or refuses the call when that
    /// goes over <paramref name="limit"/>.
    /// </summary>
    public static async Task TakeChangesAsync(IServiceProvider services, string caller, int limit, int changes, CancellationToken cancellationToken)
    {
        var storage = services.GetRequiredService<IJobStorage>();
        var minute = RateLimiter.WindowStart(services.GetRequiredService<TimeProvider>().GetUtcNow(), OneMinute);
        var counter = RateLimiter.Counter("remote", caller, minute);
        if (await RateLimiter.AddAsync(storage, counter, changes, minute, OneMinute, cancellationToken) <= limit)
        {
            return;
        }

        await RateLimiter.AddAsync(storage, counter, -changes, minute, OneMinute, CancellationToken.None);
        throw new CronlynException(
            CronlynErrorCodes.RateLimited,
            changes == 1
                ? $"'{caller}' made {limit} changes this minute, the limit (MaxChangesPerMinute); call again from {minute + OneMinute:O}."
                : $"This call may make {changes} changes, more than '{caller}' has left this minute under the limit of {limit} (MaxChangesPerMinute).",
            changes == 1
                ? "Wait for the next minute, or raise MaxChangesPerMinute in cronlyn.AddSecurity(...)."
                : "Pass a lower limit, wait for the next minute, or raise MaxChangesPerMinute in cronlyn.AddSecurity(...).");
    }

    /// <summary>When the caller's next minute starts: how long a refused caller waits (<c>Retry-After</c>).</summary>
    public static TimeSpan UntilNextMinute(IServiceProvider services)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        return RateLimiter.WindowStart(now, OneMinute) + OneMinute - now;
    }

    /// <summary>Gives back changes a call reserved and did not make (a bulk call that changed fewer jobs than its limit).</summary>
    public static async Task GiveBackChangesAsync(IServiceProvider services, string caller, int changes)
    {
        if (changes > 0)
        {
            var minute = RateLimiter.WindowStart(services.GetRequiredService<TimeProvider>().GetUtcNow(), OneMinute);
            await RateLimiter.AddAsync(services.GetRequiredService<IJobStorage>(), RateLimiter.Counter("remote", caller, minute), -changes, minute, OneMinute, CancellationToken.None);
        }
    }

    /// <summary>
    /// A call whose action requires approval: without <c>approvalRequestId</c>, creates an approval request for the call's exact arguments and
    /// returns it (the call changes nothing). With the id of an unused request this caller asked for on this surface, approved for the same
    /// operation and the same arguments, returns null and the call goes on; any other id is refused with <see cref="CronlynErrorCodes.ApprovalInvalid"/>.
    /// </summary>
    public static async Task<ApprovalRequest?> RequireApprovalAsync(
        IServiceProvider services, string source, string caller, string operation, IReadOnlyDictionary<string, JsonElement> arguments, CancellationToken cancellationToken)
    {
        var canonical = CanonicalArguments(arguments);
        var approvals = services.GetRequiredService<ApprovalService>();
        if (Argument(arguments, "approvalRequestId") is { ValueKind: JsonValueKind.Number } idArgument && idArgument.TryGetInt64(out var id))
        {
            // An approval is good for one call, by the caller that asked for it, on the surface and with the arguments it was asked for:
            // the redemption counter is atomic across nodes.
            var approved = await approvals.GetAsync(id, cancellationToken);
            if (approved is { State: ApprovalState.Approved } && approved.Source == source && approved.Action == operation && approved.Arguments == canonical
                && approved.RequestedBy == caller
                && await services.GetRequiredService<IJobStorage>().IncrementCounterAsync($"cronlyn:approvals:{id}:redeemed", 1, DateTimeOffset.MaxValue, cancellationToken) == 1)
            {
                return null;
            }

            throw new CronlynException(
                CronlynErrorCodes.ApprovalInvalid,
                $"Approval request {id} is not an unused approved request of this caller for {operation} with these arguments (state: {approved?.State.ToString() ?? "not found"}); nothing changed.",
                $"Call {operation} again without approvalRequestId to ask for a new approval, then repeat the same call with the new id once a user approves it.");
        }

        return await approvals.RequestAsync(new NewApprovalRequest
        {
            Source = source,
            RequestedBy = caller,
            Action = operation,
            Target = Target(arguments),
            Arguments = canonical,
        }, cancellationToken);
    }

    /// <summary>True when the call needs an approval check: its action is held, or it carries an approval to redeem; never for a dry run.</summary>
    public static bool NeedsApproval(CronlynAuthorization authorization, CronlynAction action, IReadOnlyDictionary<string, JsonElement> arguments)
        => action != CronlynAction.Read && Argument(arguments, "dryRun") is not { ValueKind: JsonValueKind.True }
           && (authorization.ApprovalActions.Contains(action) || Argument(arguments, "approvalRequestId") is { ValueKind: JsonValueKind.Number });

    /// <summary>
    /// The arguments an approval is bound to: names in lower case (callers may send them in any case), sorted, without
    /// <c>approvalRequestId</c> and <c>dryRun</c>; values as the caller sent them.
    /// </summary>
    public static string CanonicalArguments(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        var bound = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in arguments)
        {
            var key = name.ToLowerInvariant();
            if (key is not ("approvalrequestid" or "dryrun") && !bound.TryAdd(key, value))
            {
                throw new CronlynException(
                    CronlynErrorCodes.ApprovalInvalid,
                    $"The argument '{name}' is given twice, in different cases; nothing changed.",
                    "Give each argument once.");
            }
        }

        return JsonSerializer.Serialize(bound, RemoteJson.Default.SortedDictionaryStringJsonElement);
    }

    /// <summary>Records a remote call in the audit log: the caller, the surface, the operation, its arguments and its result.</summary>
    public static Task AuditAsync(
        IServiceProvider services, string source, string caller, string operation, IReadOnlyDictionary<string, JsonElement> arguments, string? result, bool succeeded,
        CancellationToken cancellationToken)
        => services.GetRequiredService<IJobStorage>().AppendAuditAsync(new AuditEntry
        {
            Timestamp = services.GetRequiredService<TimeProvider>().GetUtcNow(),
            Actor = caller,
            Source = source,
            Action = operation,
            Target = Target(arguments),
            Arguments = arguments.Count == 0 ? null : services.GetRequiredService<SecretRedactor>().Redact(
                JsonSerializer.Serialize(new Dictionary<string, JsonElement>(arguments, StringComparer.Ordinal), RemoteJson.Default.DictionaryStringJsonElement)),
            Result = result,
            Succeeded = succeeded,
        }, cancellationToken);

    /// <summary>An argument by its exact name: the checks must read the argument the operation binds, and both surfaces refuse a name in another case.</summary>
    public static JsonElement? Argument(IReadOnlyDictionary<string, JsonElement> arguments, string name)
        => arguments.TryGetValue(name, out var value) ? value : null;

    public static string? String(IReadOnlyDictionary<string, JsonElement> arguments, string key)
        => Argument(arguments, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
