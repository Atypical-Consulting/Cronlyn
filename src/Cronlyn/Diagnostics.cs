using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using Cronlyn.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cronlyn;

/// <summary>Cronlyn's telemetry names: an <see cref="ActivitySource"/> and a <see cref="Meter"/> named <c>Cronlyn</c>.</summary>
public static class CronlynTelemetry
{
    public const string ActivitySourceName = "Cronlyn";
    public const string MeterName = "Cronlyn";

    public const string JobsExecuted = "cronlyn.jobs.executed";
    public const string JobsFailed = "cronlyn.jobs.failed";
    public const string JobsDuration = "cronlyn.jobs.duration";
    public const string QueueDepth = "cronlyn.queue.depth";

    public const string JobNameTag = "cronlyn.job.name";
    public const string QueueNameTag = "cronlyn.queue.name";

    public const string HealthCheckName = "cronlyn-storage";

    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName);
    internal static readonly Meter Meter = new(MeterName);
}

/// <summary>The <c>cronlyn-storage</c> health check: <c>Unhealthy</c> when the storage provider is unreachable.</summary>
internal sealed class CronlynStorageHealthCheck(IJobStorage storage) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await storage.PingAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception exception)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "The Cronlyn storage provider is unreachable.", exception);
        }
    }
}

/// <summary>Explains why a job failed. Rule-based in <c>Cronlyn</c>; <c>Cronlyn.AI</c> replaces it with an LLM that writes from the same facts.</summary>
public interface IFailureExplainer
{
    Task<FailureExplanation> ExplainAsync(JobId jobId, CancellationToken cancellationToken = default);
}

/// <summary>The same shape with or without an LLM.</summary>
public sealed record FailureExplanation
{
    public required string Summary { get; init; }
    public required string ProbableCause { get; init; }
    public required IReadOnlyList<string> SuggestedFixes { get; init; }

    /// <summary>The attempts the explanation is based on (the retry history).</summary>
    public required IReadOnlyList<JobAttempt> Attempts { get; init; }

    /// <summary>The log lines the explanation is based on, secrets redacted.</summary>
    public required IReadOnlyList<string> LogLines { get; init; }

    /// <summary>Failed attempts grouped by exception type.</summary>
    public IReadOnlyList<ErrorGroup> ErrorGroups { get; init; } = [];

    public DateTimeOffset? FirstFailureAt { get; init; }
    public DateTimeOffset? LastFailureAt { get; init; }

    /// <summary>True when an LLM wrote the explanation.</summary>
    public bool WrittenByModel { get; init; }
}

public sealed record ErrorGroup(string ExceptionType, int Count, string? SampleMessage);

internal sealed class RuleBasedFailureExplainer(IJobStorage storage, SecretRedactor redactor) : IFailureExplainer
{
    internal IJobStorage Storage { get; } = storage;
    internal SecretRedactor Redactor { get; } = redactor;

    public Task<FailureExplanation> ExplainAsync(JobId jobId, CancellationToken cancellationToken = default)
        => throw new NotImplementedException();
}

/// <summary>Replaces secrets (connection-string passwords, bearer tokens, API keys, plus <see cref="CronlynBuilder.Redaction"/>) with <c>[REDACTED]</c>.</summary>
public sealed class SecretRedactor(IEnumerable<Regex> extraPatterns)
{
    public const string Replacement = "[REDACTED]";

    internal IReadOnlyList<Regex> ExtraPatterns { get; } = [.. extraPatterns];

    public string Redact(string text) => throw new NotImplementedException();
}
