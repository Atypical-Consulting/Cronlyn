using System.Security.Claims;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn;

/// <summary>
/// What a user may do with Cronlyn: one permission model for the dashboard, the MCP server and <see cref="ApprovalService"/>.
/// In configuration and error messages each permission has a name: <c>jobs:read</c>, <c>jobs:write</c>, <c>jobs:delete</c>,
/// <c>approvals:decide</c>, <c>audit:read</c>.
/// </summary>
[Flags]
public enum CronlynPermissions
{
    /// <summary>No permission: what an anonymous user, or a signed-in user who matches no rule, has.</summary>
    None = 0,

    /// <summary><c>jobs:read</c>: see jobs, executions, logs and failure explanations, list approval requests, open the dashboard.</summary>
    JobsRead = 1,

    /// <summary><c>jobs:write</c>: schedule, retry, cancel, trigger, pause and resume jobs, change schedules.</summary>
    JobsWrite = 2,

    /// <summary><c>jobs:delete</c>: delete jobs.</summary>
    JobsDelete = 4,

    /// <summary><c>approvals:decide</c>: approve or reject approval requests.</summary>
    ApprovalsDecide = 8,

    /// <summary><c>audit:read</c>: read the dashboard's audit page.</summary>
    AuditRead = 16,

    /// <summary>Every permission above.</summary>
    All = JobsRead | JobsWrite | JobsDelete | ApprovalsDecide | AuditRead,
}

/// <summary>An action on a job, as the rules given to <see cref="CronlynSecurityBuilder.Authorize"/> see it.</summary>
public enum CronlynAction
{
    /// <summary>See the job: in a list, its page, its logs, its failure explanation. Needs <c>jobs:read</c>.</summary>
    Read,

    /// <summary>Enqueue, delay or schedule a job type (MCP <c>schedule_job</c>). Needs <c>jobs:write</c>.</summary>
    Schedule,

    /// <summary>Replay a dead-lettered job, alone or in bulk. Needs <c>jobs:write</c>.</summary>
    Retry,

    /// <summary>Needs <c>jobs:write</c>.</summary>
    Cancel,

    /// <summary>Run a recurring job now. Needs <c>jobs:write</c>.</summary>
    Trigger,

    /// <summary>Needs <c>jobs:write</c>.</summary>
    Pause,

    /// <summary>Needs <c>jobs:write</c>.</summary>
    Resume,

    /// <summary>Change a recurring job's cron or time zone. Needs <c>jobs:write</c>.</summary>
    ChangeSchedule,

    /// <summary>Needs <c>jobs:delete</c>.</summary>
    Delete,

    /// <summary>Approve an approval request about the job. Needs <c>approvals:decide</c>.</summary>
    Approve,

    /// <summary>Reject an approval request about the job. Needs <c>approvals:decide</c>.</summary>
    Reject,

    /// <summary>Change the due time or the payload of a job that has not started (MCP <c>update_job</c>). Needs <c>jobs:write</c>.</summary>
    Update,
    /// <summary>Remove a recurring job created at runtime (MCP <c>unschedule_job</c>). Needs <c>jobs:write</c>.</summary>
    Unschedule,
}

/// <summary>The job an action applies to.</summary>
/// <param name="Name">The job's name: a job type, a recurring job, or for a workflow's approval request the workflow.</param>
/// <param name="Queue">The job's queue: the execution's, or the registration's for a job type or a recurring job. Null when unknown
/// (a recurring job that never ran, seen from an app that does not register it).</param>
/// <param name="Id">The execution's id, when the action is about one execution.</param>
public sealed record JobTarget(string Name, string? Queue, JobId? Id = null)
{
    /// <summary>The recurring job the action is about, when it is about one: <see cref="Name"/> is then its job type.</summary>
    public string? RecurringJobName { get; init; }

    /// <summary>The execution's tenant, when the action is about one execution and it has one.</summary>
    public string? Tenant { get; init; }
}

/// <summary>Configures <see cref="CronlynAuthorization"/> inside <c>cronlyn.AddSecurity(s => ...)</c>.</summary>
public sealed class CronlynSecurityBuilder
{
    internal CronlynSecurityBuilder(IServiceCollection services, CronlynAuthorization authorization)
    {
        Services = services;
        Authorization = authorization;
    }

    /// <summary>The application's services, for extension methods that add an authentication scheme (API keys, OpenID Connect).</summary>
    public IServiceCollection Services { get; }

    internal CronlynAuthorization Authorization { get; }

    /// <summary>Users in <paramref name="role"/> (<see cref="ClaimsPrincipal.IsInRole"/>, any authentication scheme) get <paramref name="permissions"/>.</summary>
    public CronlynSecurityBuilder MapRole(string role, CronlynPermissions permissions)
        => Grant(user => user.IsInRole(role) ? permissions : CronlynPermissions.None);

    /// <summary>
    /// Callers whose token carries the OAuth scope <paramref name="scope"/> get <paramref name="permissions"/>. Scopes are read from the
    /// <c>scope</c> and <c>scp</c> claims (space-separated or one claim each), as JWT bearer and OpenID Connect handlers issue them.
    /// </summary>
    public CronlynSecurityBuilder MapScope(string scope, CronlynPermissions permissions)
        => Grant(user => user.Claims.Any(c => ScopeClaimTypes.Contains(c.Type) && c.Value.Split(' ').Contains(scope, StringComparer.Ordinal))
            ? permissions
            : CronlynPermissions.None);

    /// <summary>Users with the claim <paramref name="type"/> = <paramref name="value"/> (exact match) get <paramref name="permissions"/>.</summary>
    public CronlynSecurityBuilder MapClaim(string type, string value, CronlynPermissions permissions)
        => Grant(user => user.HasClaim(type, value) ? permissions : CronlynPermissions.None);

    /// <summary>
    /// A rule every action must pass, on top of its permission, on the server: dashboard actions, MCP tools and approvals decided in code.
    /// Jobs it refuses for <see cref="CronlynAction.Read"/> are left out of lists. With several rules, every one must allow the action.
    /// </summary>
    public CronlynSecurityBuilder Authorize(Func<ClaimsPrincipal, CronlynAction, JobTarget, bool> rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        Authorization.Rules.Add(rule);
        return this;
    }

    /// <summary>
    /// How often an open dashboard runs the checks of <see cref="RevalidateDashboardUser"/> on its user. 1 minute by default. An expired
    /// sign-in cookie is noticed at once, whatever the interval.
    /// </summary>
    public TimeSpan DashboardRevalidationInterval
    {
        get => Authorization.DashboardRevalidationInterval;
        set => Authorization.DashboardRevalidationInterval = value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "The interval must be positive.");
    }

    /// <summary>
    /// Keeps the dashboard answering local requests with every job action and the audit log, as without <c>AddSecurity</c>, next to the
    /// permission model: for a local app with no sign-in of its own that only adds API keys for agents. <see langword="false"/> by default.
    /// Remote requests are still refused, and the MCP endpoint and the HTTP API keep their own authentication. Cannot be combined with a
    /// dashboard sign-in (<c>AddOidc</c>): the app then fails at startup.
    /// </summary>
    public bool KeepLocalDashboard
    {
        get => Authorization.KeepLocalDashboard;
        set => Authorization.KeepLocalDashboard = value;
    }

    /// <summary>
    /// The permission a user needs to see job payloads, on the dashboard and through MCP: <see cref="CronlynPermissions.JobsWrite"/> by default,
    /// since a payload often holds personal data. Users without it see <c>[REDACTED]</c> in place of the whole payload; users with it see the
    /// payload with its secrets redacted. <see cref="CronlynPermissions.JobsRead"/> shows payloads to every reader.
    /// </summary>
    public CronlynPermissions PayloadPermission
    {
        get => Authorization.PayloadPermission;
        set => Authorization.PayloadPermission = value;
    }

    /// <summary>
    /// Adds a check that an open dashboard runs on its user every <see cref="DashboardRevalidationInterval"/>, with the services of the
    /// dashboard's circuit: return false for a user who is no longer valid (disabled, role revoked, security stamp changed). The dashboard then
    /// refuses every action of that user and reloads the page, so the next request signs them in again. A dashboard keeps the user it was
    /// opened with otherwise, since a Blazor circuit never sees the cookie again.
    /// </summary>
    public CronlynSecurityBuilder RevalidateDashboardUser(Func<ClaimsPrincipal, IServiceProvider, CancellationToken, Task<bool>> isValid)
    {
        ArgumentNullException.ThrowIfNull(isValid);
        Authorization.DashboardRevalidations.Add(isValid);
        return this;
    }

    /// <summary>
    /// Adds job types (by name) that remote callers, such as MCP agents, may schedule; scheduling any other is refused with
    /// <c>CRN-JOB-NOT-EXPOSED</c>. None by default. Every job can still be read.
    /// </summary>
    public CronlynSecurityBuilder ExposeJobs(params string[] jobNames)
    {
        ArgumentNullException.ThrowIfNull(jobNames);
        Authorization.ExposedJobs.UnionWith(jobNames);
        return this;
    }

    /// <summary>
    /// A remote caller's call that performs one of <paramref name="actions"/> changes nothing: it creates an approval request, and goes ahead
    /// once a user with <c>approvals:decide</c> approves it. It holds every tool that performs the action, bulk ones included; the dashboard
    /// and code are never held.
    /// </summary>
    public CronlynSecurityBuilder RequireApproval(params CronlynAction[] actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        foreach (var action in actions)
        {
            if (action is CronlynAction.Read or CronlynAction.Approve or CronlynAction.Reject || !Enum.IsDefined(action))
            {
                throw new ArgumentOutOfRangeException(nameof(actions), action, "Only an action that changes a job can require approval.");
            }
        }

        Authorization.ApprovalActions.UnionWith(actions);
        return this;
    }

    /// <summary>
    /// At most this many changes per remote caller per minute (fixed windows aligned on the UTC clock, counted across all nodes), one per job a
    /// bulk call changes, dry runs excepted; a call over the limit changes nothing and is refused with <c>CRN-RATE-LIMITED</c>. Null, the
    /// default: no limit.
    /// </summary>
    public int? MaxChangesPerMinute
    {
        get => Authorization.MaxChangesPerMinute;
        set => Authorization.MaxChangesPerMinute = value is <= 0
            ? throw new ArgumentOutOfRangeException(nameof(value), value, "The limit must be positive.")
            : value;
    }

    /// <summary>Adds a source of permissions (the API keys of <c>Cronlyn.Mcp</c> use it).</summary>
    internal CronlynSecurityBuilder Grant(Func<ClaimsPrincipal, CronlynPermissions> grant)
    {
        Authorization.Grants.Add(grant);
        return this;
    }

    private static readonly HashSet<string> ScopeClaimTypes =
    [
with(StringComparer.OrdinalIgnoreCase),         "scope", "scp", "http://schemas.microsoft.com/identity/claims/scope",
    ];
}

/// <summary>
/// The permission model, configured with <c>cronlyn.AddSecurity(...)</c>. Without it, the defaults apply: any authenticated caller has
/// <c>jobs:read</c>, users in the role <see cref="ApprovalService.DefaultApproverRole"/> have <c>approvals:decide</c>, and the dashboard
/// answers local requests only. With it, a user has exactly the permissions of the rules they match, and nothing else.
/// </summary>
public sealed class CronlynAuthorization
{
    internal CronlynAuthorization()
    {
    }

    internal List<Func<ClaimsPrincipal, CronlynPermissions>> Grants { get; } = [];

    internal List<Func<ClaimsPrincipal, CronlynAction, JobTarget, bool>> Rules { get; } = [];

    /// <summary>The schemes the dashboard authenticates with (the OIDC preset's cookie); empty: the app's default scheme.</summary>
    internal List<string> DashboardSchemes { get; } = [];

    /// <summary>See <see cref="CronlynSecurityBuilder.DashboardRevalidationInterval"/>.</summary>
    internal TimeSpan DashboardRevalidationInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>See <see cref="CronlynSecurityBuilder.PayloadPermission"/>.</summary>
    internal CronlynPermissions PayloadPermission { get; set; } = CronlynPermissions.JobsWrite;

    /// <summary>A payload as a user with <paramref name="permissions"/> may see it: secrets redacted, or all of it replaced without <see cref="PayloadPermission"/>.</summary>
    internal string? ShowPayload(CronlynPermissions permissions, string? payload, SecretRedactor redactor)
        => payload is null ? null : permissions.HasFlag(PayloadPermission) ? redactor.Redact(payload) : SecretRedactor.Replacement;

    /// <summary>See <see cref="CronlynSecurityBuilder.RevalidateDashboardUser"/>.</summary>
    internal List<Func<ClaimsPrincipal, IServiceProvider, CancellationToken, Task<bool>>> DashboardRevalidations { get; } = [];

    /// <summary>The schemes the MCP endpoint authenticates with on top of the app's default scheme (API keys).</summary>
    internal List<string> RemoteSchemes { get; } = [];

    /// <summary>See <see cref="CronlynSecurityBuilder.KeepLocalDashboard"/>.</summary>
    internal bool KeepLocalDashboard { get; set; }

    /// <summary>True once <c>cronlyn.AddSecurity(...)</c> is called.</summary>
    internal bool IsConfigured { get; set; }

    /// <summary>The permissions of <paramref name="user"/>. An unauthenticated user has none.</summary>
    public CronlynPermissions GetPermissions(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);

        // Only authenticated identities count: a principal can carry an anonymous identity next to a signed-in one.
        var authenticated = new ClaimsPrincipal(user.Identities.Where(i => i.IsAuthenticated));
        if (!authenticated.Identities.Any())
        {
            return CronlynPermissions.None;
        }

        if (!IsConfigured)
        {
            return CronlynPermissions.JobsRead
                | (authenticated.IsInRole(ApprovalService.DefaultApproverRole) ? CronlynPermissions.ApprovalsDecide : CronlynPermissions.None);
        }

        return Grants.Aggregate(CronlynPermissions.None, (permissions, grant) => permissions | grant(authenticated));
    }

    /// <summary>Whether <paramref name="user"/> may perform <paramref name="action"/> on <paramref name="job"/>: its permission, then every rule.</summary>
    public bool IsAllowed(ClaimsPrincipal user, CronlynAction action, JobTarget job)
        => GetPermissions(user).HasFlag(RequiredPermission(action)) && RulesAllow(user, action, job);

    /// <summary>The permission <paramref name="action"/> needs.</summary>
    public static CronlynPermissions RequiredPermission(CronlynAction action) => action switch
    {
        CronlynAction.Read => CronlynPermissions.JobsRead,
        CronlynAction.Delete => CronlynPermissions.JobsDelete,
        CronlynAction.Approve or CronlynAction.Reject => CronlynPermissions.ApprovalsDecide,
        _ => CronlynPermissions.JobsWrite,
    };

    /// <summary>The rules of <see cref="CronlynSecurityBuilder.Authorize"/> only, for callers that checked the permission themselves.</summary>
    internal bool RulesAllow(ClaimsPrincipal user, CronlynAction action, JobTarget job) => Rules.All(rule => rule(user, action, job));

    /// <summary><c>jobs:read</c> for <see cref="CronlynPermissions.JobsRead"/>, and so on. A combination is comma-separated.</summary>
    internal static string Name(CronlynPermissions permissions)
        => string.Join(", ", Names.Where(n => n.Value != CronlynPermissions.None && permissions.HasFlag(n.Value)).Select(n => n.Key));

    /// <summary>The permission named <paramref name="name"/> (<c>jobs:read</c>...), or null.</summary>
    internal static CronlynPermissions? Parse(string name) => Names.TryGetValue(name.Trim(), out var permission) ? permission : null;

    private static readonly Dictionary<string, CronlynPermissions> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jobs:read"] = CronlynPermissions.JobsRead,
        ["jobs:write"] = CronlynPermissions.JobsWrite,
        ["jobs:delete"] = CronlynPermissions.JobsDelete,
        ["approvals:decide"] = CronlynPermissions.ApprovalsDecide,
        ["audit:read"] = CronlynPermissions.AuditRead,
    };

    /// <summary>
    /// What the permission settings look like, to tell whether an <c>AddSecurity</c> call changed them: the agent settings (exposed job
    /// types, approvals, change cap) alone do not turn the permission model on.
    /// </summary>
    internal object PermissionSettings()
        => (Grants.Count, Rules.Count, DashboardSchemes.Count, RemoteSchemes.Count, DashboardRevalidations.Count, PayloadPermission, DashboardRevalidationInterval);

    /// <summary>The job types remote callers may schedule (<c>s.ExposeJobs</c>).</summary>
    internal HashSet<string> ExposedJobs { get; } = [with(StringComparer.Ordinal)];

    /// <summary>The actions a remote caller's call needs a human approval for (<c>s.RequireApproval</c>).</summary>
    internal HashSet<CronlynAction> ApprovalActions { get; } = [];

    /// <summary>The changes a remote caller may make per minute (<c>s.MaxChangesPerMinute</c>); null: no limit.</summary>
    internal int? MaxChangesPerMinute { get; set; }
}

/// <summary>What an action applies to, resolved from storage and registrations, for <see cref="CronlynAuthorization"/>.</summary>
internal static class JobTargets
{
    /// <summary>The job name of a target that stands for every job of a queue (a queue paused or resumed).</summary>
    public const string AnyJob = "*";

    public static JobTarget Of(JobExecution job) => new(job.JobName, job.Queue, job.Id) { Tenant = job.Tenant };

    /// <summary>A job type or a recurring job: the queue of its registration, else of its latest execution.</summary>
    public static async Task<JobTarget> OfNameAsync(string name, IJobStorage storage, JobRegistry registry, CancellationToken cancellationToken = default)
    {
        if (registry.Find(name) is { } definition)
        {
            return new JobTarget(name, definition.Options.Queue ?? "default");
        }

        var latest = (await storage.QueryJobsAsync(new JobQuery { JobName = name, Limit = 1 }, cancellationToken)).Items;
        return new JobTarget(name, latest.Count > 0 ? latest[0].Queue : null);
    }

    /// <summary>The job an approval request is about: the execution an agent's call names, else the recurring job or the workflow.</summary>
    public static async Task<JobTarget> OfApprovalAsync(ApprovalRequest approval, IJobStorage storage, JobRegistry registry, CancellationToken cancellationToken = default)
    {
        if (approval.Source != "workflow" && approval.Target is { } target && JobId.TryParse(target, out var id) && await storage.GetJobAsync(id, cancellationToken) is { } job)
        {
            return Of(job);
        }

        return await OfNameAsync(approval.Source == "workflow" ? approval.RequestedBy : approval.Target ?? approval.Action, storage, registry, cancellationToken);
    }
}
