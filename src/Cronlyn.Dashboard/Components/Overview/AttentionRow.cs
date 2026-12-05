using System.ComponentModel;

namespace Cronlyn.Dashboard.Internal.Overview;

/// <summary>
/// One row of the Overview's Needs attention panel: a subject, what is wrong with it, and the one action that applies. Public only because
/// the Razor compiler makes <see cref="NeedsAttention"/> public; not a contract.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class AttentionRow
{
    /// <summary>The <see cref="HealthItemKind"/> name of the item, or <c>Approval</c> for a pending approval request.</summary>
    public required string Kind { get; init; }

    /// <summary>The job, queue, node or recurring job the row is about (the approval's target for an approval).</summary>
    public required string Target { get; init; }

    /// <summary>The row's heading: the target, or "Review #1 waiting" for an approval.</summary>
    public required string Subject { get; init; }

    /// <summary>Where the subject links: the job page, the Runs page filtered on the queue, Workers, the approval.</summary>
    public string? Link { get; init; }

    /// <summary>The line under the subject, before the time when there is one.</summary>
    public required string Meta { get; init; }

    /// <summary>When it started, shown after the meta line as a relative time; null for none.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>The tooltip: the health item's message, verbatim.</summary>
    public required string Title { get; init; }

    /// <summary>The Lucide glyph in front of the row.</summary>
    public required string Glyph { get; init; }

    /// <summary>The CSS class that colours the glyph (a state class such as <c>s-dead-lettered</c>).</summary>
    public required string Tone { get; init; }

    /// <summary>The job's dead-lettered executions, which Retry replays; 0 for none.</summary>
    public long DeadLettered { get; init; }

    /// <summary>A paused queue or recurring job, which Resume resumes.</summary>
    public bool Resumable { get; init; }

    /// <summary>Whether the user may retry or resume it: without, the action is hidden (and the server refuses it).</summary>
    public bool Allowed { get; init; }
}
