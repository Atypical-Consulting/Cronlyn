using Cronlyn.Storage;

namespace Cronlyn.Dashboard.Components;

/// <summary>
/// What an approval request is about, for people: the execution an agent's call names (with its job and state), else the recurring job
/// or the workflow, with the dashboard page that shows it.
/// </summary>
internal sealed record ApprovalTarget(string Name, string Href, JobExecution? Execution)
{
    public static async Task<ApprovalTarget?> OfAsync(ApprovalRequest request, IJobStorage storage)
    {
        if (request.Target is { } target && JobId.TryParse(target, out var id) && await storage.GetJobAsync(id) is { } job)
        {
            return new ApprovalTarget(job.JobName, $"executions/{job.Id}", job);
        }

        var name = request.Source == "workflow" ? request.RequestedBy : request.Target;
        return name is null ? null : new ApprovalTarget(name, $"jobs/{Uri.EscapeDataString(name)}", null);
    }

    /// <summary>The chip class of an approval state: pending stands out, the decided ones read as their outcome.</summary>
    public static string Css(ApprovalState state) => state switch
    {
        ApprovalState.Pending => "a-pending",
        ApprovalState.Approved => "s-succeeded",
        ApprovalState.Rejected => "s-dead-lettered",
        _ => "s-expired",
    };

    public static string Glyph(ApprovalState state) => state switch
    {
        ApprovalState.Pending => "hourglass",
        ApprovalState.Approved => "circle-check",
        ApprovalState.Rejected => "circle-x",
        _ => "hourglass",
    };
}
