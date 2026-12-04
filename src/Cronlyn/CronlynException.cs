namespace Cronlyn;

/// <summary>Every Cronlyn error: a stable <see cref="Code"/>, a message for humans, a suggested <see cref="Fix"/> and a help link.</summary>
public class CronlynException : Exception
{
    public CronlynException(string code, string message, string fix, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Fix = fix;
        HelpLink = $"https://cronlyn.dev/errors/{code}";
    }

    /// <summary>A stable code such as <c>CRN-SCHED-AMBIGUOUS</c>, safe to handle in code. See <see cref="CronlynErrorCodes"/>.</summary>
    public string Code { get; }

    public string Fix { get; }

    /// <summary>Precise alternatives, when the error proposes some (for example an ambiguous schedule).</summary>
    public IReadOnlyList<string> Alternatives { get; init; } = [];
}

public static class CronlynErrorCodes
{
    public const string ScheduleAmbiguous = "CRN-SCHED-AMBIGUOUS";
    public const string ScheduleUnrecognized = "CRN-SCHED-UNRECOGNIZED";
    public const string PayloadNoMigration = "CRN-PAYLOAD-NO-MIGRATION";
    public const string LlmInvalidOutput = "CRN-LLM-INVALID-OUTPUT";
    public const string LlmBudgetExceeded = "CRN-LLM-BUDGET-EXCEEDED";
    public const string LlmRateLimited = "CRN-LLM-RATE-LIMITED";
    public const string McpForbidden = "CRN-MCP-FORBIDDEN";
    public const string McpJobNotExposed = "CRN-MCP-JOB-NOT-EXPOSED";
    public const string ApprovalForbidden = "CRN-APPROVAL-FORBIDDEN";
}
