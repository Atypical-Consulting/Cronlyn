namespace Cronlyn;

/// <summary>Every Cronlyn error: a stable <see cref="Code"/>, a message for humans, a suggested <see cref="Fix"/> and a help link.</summary>
public sealed class CronlynException : Exception
{
    /// <summary>Creates an error with its code, message and fix; the help link is built from the code.</summary>
    /// <param name="code">A stable code from <see cref="CronlynErrorCodes"/>.</param>
    /// <param name="message">What went wrong, for humans.</param>
    /// <param name="fix">What to do about it.</param>
    /// <param name="innerException">The exception that caused this one, if any.</param>
    public CronlynException(string code, string message, string fix, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Fix = fix;
        base.HelpLink = $"https://cronlyn.dev/errors/{code}";
    }

    /// <summary>A stable code such as <c>CRN-SCHED-AMBIGUOUS</c>, safe to handle in code. See <see cref="CronlynErrorCodes"/>.</summary>
    public string Code { get; }

    /// <summary>The suggested fix, for humans.</summary>
    public string Fix { get; }

    /// <summary>Precise alternatives, when the error proposes some (for example an ambiguous schedule).</summary>
    public IReadOnlyList<string> Alternatives { get; init; } = [];

    /// <summary>
    /// With <see cref="CronlynErrorCodes.ApprovalRequired"/>, the id of the approval request the server created: a person approves it in
    /// the dashboard; null otherwise.
    /// </summary>
    public long? ApprovalRequestId { get; init; }
}

/// <summary>The stable codes of <see cref="CronlynException.Code"/>.</summary>
public static class CronlynErrorCodes
{
    /// <summary>A natural-language schedule is ambiguous; the error proposes at least two alternatives.</summary>
    public const string ScheduleAmbiguous = "CRN-SCHED-AMBIGUOUS";

    /// <summary>The rules do not recognize a natural-language schedule and no LLM is configured.</summary>
    public const string ScheduleUnrecognized = "CRN-SCHED-UNRECOGNIZED";

    /// <summary>A schedule, a recurring job name, a calendar or a declaration is invalid (the message names the field); nothing was stored.</summary>
    public const string ScheduleInvalid = "CRN-SCHED-INVALID";

    /// <summary>A recurring job name already belongs to another job type; nothing changed.</summary>
    public const string RecurringConflict = "CRN-RECURRING-CONFLICT";

    /// <summary>A recurring job declared in code or configuration cannot be removed at runtime: the next start would bring it back.</summary>
    public const string RecurringDeclared = "CRN-RECURRING-DECLARED";

    /// <summary>A stored payload has no migration path to the current version.</summary>
    public const string PayloadNoMigration = "CRN-PAYLOAD-NO-MIGRATION";

    /// <summary>Every structured-output attempt was invalid; the job moves to <see cref="JobState.DeadLettered"/>.</summary>
    public const string LlmInvalidOutput = "CRN-LLM-INVALID-OUTPUT";

    /// <summary>An execution used its whole token budget; the job moves to <see cref="JobState.DeadLettered"/>.</summary>
    public const string LlmBudgetExceeded = "CRN-LLM-BUDGET-EXCEEDED";

    /// <summary>The provider throttled a job for more than 1 hour in total; the job moves to <see cref="JobState.DeadLettered"/>.</summary>
    public const string LlmRateLimited = "CRN-LLM-RATE-LIMITED";

    /// <summary>A backfill's range is not in the past, ends before it starts, or holds more than 1000 occurrences; nothing was created.</summary>
    public const string BackfillRange = "CRN-BACKFILL-RANGE";

    /// <summary>The <c>AsAIFunction</c> of a job type not allowed as an LLM tool (<c>job.AllowAsTool</c>) was asked for.</summary>
    public const string LlmToolNotAllowed = "CRN-LLM-TOOL-NOT-ALLOWED";

    /// <summary>A remote caller lacks the permission an operation needs (the error names it), or an <c>Authorize</c> rule refuses it the job.</summary>
    public const string Forbidden = "CRN-FORBIDDEN";

    /// <summary>A remote caller made more changes in the current minute than <c>MaxChangesPerMinute</c> allows; nothing changed.</summary>
    public const string RateLimited = "CRN-RATE-LIMITED";

    /// <summary>A remote caller tried to schedule a job type that <c>ExposeJobs</c> does not list.</summary>
    public const string JobNotExposed = "CRN-JOB-NOT-EXPOSED";

    /// <summary>
    /// A call redeemed an approval request that is not an unused, approved request of the same caller for exactly this operation and these
    /// arguments; nothing changed.
    /// </summary>
    public const string ApprovalInvalid = "CRN-APPROVAL-INVALID";

    /// <summary>The server holds the call until a person approves it; the request's id is in the error, and nothing changed.</summary>
    public const string ApprovalRequired = "CRN-APPROVAL-REQUIRED";

    /// <summary>The job, recurring job or approval request a call names does not exist.</summary>
    public const string NotFound = "CRN-NOT-FOUND";

    /// <summary>The job's state does not allow the call, for example retrying a running job; nothing changed.</summary>
    public const string JobState = "CRN-JOB-STATE";

    /// <summary>An input is outside its documented limits (an empty bulk filter, a limit out of range, an unknown argument); nothing changed.</summary>
    public const string InvalidRequest = "CRN-INVALID-REQUEST";

    /// <summary>
    /// A user without <c>approvals:decide</c>, refused by an <c>Authorize</c> rule, or approving their own request (four-eyes), tried to decide
    /// a request; the request stays pending.
    /// </summary>
    public const string ApprovalForbidden = "CRN-APPROVAL-FORBIDDEN";

    /// <summary>
    /// A durable workflow run could not resume: the version of the workflow it started with is no longer registered. The job moves to
    /// <see cref="JobState.DeadLettered"/> without retrying; register that version again and replay it.
    /// </summary>
    public const string WorkflowVersionMissing = "CRN-WORKFLOW-VERSION-MISSING";

    /// <summary>
    /// A test alert was refused by its channel, or got no answer within 10 seconds; the message names the channel and the HTTP status, never the
    /// webhook URL.
    /// </summary>
    public const string AlertFailed = "CRN-ALERT-FAILED";

    /// <summary>
    /// The target of a result delivery (<c>job.SendResultTo</c>) answered a <c>3xx</c> or a <c>4xx</c> other than 408 and 429: the delivery job
    /// moves to <see cref="JobState.DeadLettered"/> without retrying; the message names the HTTP status and the client.
    /// </summary>
    public const string DeliveryRefused = "CRN-DELIVERY-REFUSED";

    /// <summary>
    /// A webhook request failed its verifier (a missing or wrong signature, a Standard Webhooks timestamp more than 5 minutes away, a missing or
    /// unknown API key, a <c>Verify</c> rule that returned false); nothing was enqueued; HTTP 401.
    /// </summary>
    public const string WebhookSignature = "CRN-WEBHOOK-SIGNATURE";

    /// <summary>A webhook body is over its <c>MaxBodySize</c> (1 MiB by default); it was not read in full and nothing was enqueued; HTTP 413.</summary>
    public const string WebhookTooLarge = "CRN-WEBHOOK-TOO-LARGE";

    /// <summary>
    /// A script job's script does not exist at startup (the host does not start), or the command that runs it (uv, an interpreter) cannot be
    /// started (the attempt fails and the retry policy applies); the message names the full path or the command.
    /// </summary>
    public const string ScriptNotFound = "CRN-SCRIPT-NOT-FOUND";

    /// <summary>A script job's script exited with a code other than 0; the message gives the exit code and the last lines of standard error.</summary>
    public const string ScriptExit = "CRN-SCRIPT-EXIT";
}
