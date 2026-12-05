using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using Cronlyn.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Cronlyn;

/// <summary>Cronlyn's telemetry names: an <see cref="ActivitySource"/> and a <see cref="Meter"/> named <c>Cronlyn</c>.</summary>
public static class CronlynTelemetry
{
    /// <summary>The name of the <see cref="ActivitySource"/>, to pass to <c>AddSource</c> in OpenTelemetry.</summary>
    public const string ActivitySourceName = "Cronlyn";

    /// <summary>The name of the <see cref="Meter"/>, to pass to <c>AddMeter</c> in OpenTelemetry.</summary>
    public const string MeterName = "Cronlyn";

    /// <summary>Counter: attempts finished, whatever the outcome.</summary>
    public const string JobsExecuted = "cronlyn.jobs.executed";

    /// <summary>Counter: attempts that failed.</summary>
    public const string JobsFailed = "cronlyn.jobs.failed";

    /// <summary>Histogram, in seconds: duration of an attempt.</summary>
    public const string JobsDuration = "cronlyn.jobs.duration";

    /// <summary>Gauge: jobs in the <see cref="JobState.Enqueued"/> state.</summary>
    public const string QueueDepth = "cronlyn.queue.depth";

    /// <summary>The metric tag carrying the job name.</summary>
    public const string JobNameTag = "cronlyn.job.name";

    /// <summary>The metric tag carrying the queue name.</summary>
    public const string QueueNameTag = "cronlyn.queue.name";

    /// <summary>The name of the storage health check: <c>Unhealthy</c> when the storage provider is unreachable.</summary>
    public const string HealthCheckName = "cronlyn-storage";

    /// <summary>The prefix of the per-job health checks: <c>cronlyn-job:&lt;job name&gt;</c>, one per job with <see cref="JobBuilderExtensions.RequireSuccessWithin{T}"/>.</summary>
    public const string JobHealthCheckPrefix = "cronlyn-job:";

    /// <summary>The tag every Cronlyn health check carries, to filter them in <c>MapHealthChecks</c>.</summary>
    public const string HealthCheckTag = "cronlyn";

    /// <summary>Histogram of the delay between a job's due time and its claim, in seconds (0 when on time).</summary>
    public const string JobsStartDelay = "cronlyn.jobs.start_delay";

    /// <summary>Up-down counter of the attempts running on this node.</summary>
    public const string JobsRunning = "cronlyn.jobs.running";

    /// <summary>Counter of the recurring occurrences a misfire policy dropped.</summary>
    public const string JobsMisfired = "cronlyn.jobs.misfired";

    /// <summary>Gauge of how long the oldest Enqueued job of each job name and queue has been due, in seconds.</summary>
    public const string QueueOldestDueAge = "cronlyn.queue.oldest_due_age";

    /// <summary>Histogram of the duration of each storage call, in seconds.</summary>
    public const string StorageDuration = "cronlyn.storage.duration";

    /// <summary>Counter of the alert messages a channel accepted.</summary>
    public const string AlertsSent = "cronlyn.alerts.sent";

    /// <summary>Counter of the alert posts a channel refused or did not answer.</summary>
    public const string AlertsFailed = "cronlyn.alerts.failed";

    /// <summary>Tag naming the storage operation of <see cref="StorageDuration"/> and of the storage spans.</summary>
    public const string StorageOperationTag = "cronlyn.storage.operation";

    /// <summary>Tag naming the alert channel of <see cref="AlertsSent"/> and <see cref="AlertsFailed"/>.</summary>
    public const string AlertChannelTag = "cronlyn.alert.channel";

    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName);
    internal static readonly Meter Meter = new(MeterName);

    internal static readonly Counter<long> Executed = Meter.CreateCounter<long>(JobsExecuted, description: "Attempts finished, whatever the outcome");
    internal static readonly Counter<long> Failed = Meter.CreateCounter<long>(JobsFailed, description: "Attempts that failed");
    internal static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(JobsDuration, unit: "s", description: "Duration of an attempt");

    /// <summary>The nodes running in this process; the queue-depth gauge reports what each last counted.</summary>
    internal static readonly ConcurrentDictionary<Engine.CronlynHostedService, byte> Nodes = new();

    internal static readonly ObservableGauge<long> QueueDepthGauge = Meter.CreateObservableGauge(
        QueueDepth,
        () => Nodes.Keys.SelectMany(node => node.QueueDepth).Select(d => new Measurement<long>(
            d.Value, new KeyValuePair<string, object?>(JobNameTag, d.Key.Job), new KeyValuePair<string, object?>(QueueNameTag, d.Key.Queue))),
        description: "Jobs in the Enqueued state");

    internal static readonly Histogram<double> StartDelay = Meter.CreateHistogram<double>(JobsStartDelay, unit: "s", description: "Delay between a job's due time and its claim");
    internal static readonly UpDownCounter<long> Running = Meter.CreateUpDownCounter<long>(JobsRunning, description: "Attempts running on this node");
    internal static readonly Counter<long> Misfired = Meter.CreateCounter<long>(JobsMisfired, description: "Recurring occurrences a misfire policy dropped");
    internal static readonly Histogram<double> StorageDurationHistogram = Meter.CreateHistogram<double>(StorageDuration, unit: "s", description: "Duration of a storage call");
    internal static readonly Counter<long> AlertsSentCounter = Meter.CreateCounter<long>(AlertsSent, description: "Alert messages a channel accepted");
    internal static readonly Counter<long> AlertsFailedCounter = Meter.CreateCounter<long>(AlertsFailed, description: "Alert posts refused or unanswered");

    // Computed when observed from the oldest due time each node reads every 15 seconds, so it keeps growing between reads.
    internal static readonly ObservableGauge<double> OldestDueAgeGauge = Meter.CreateObservableGauge(
        QueueOldestDueAge,
        () => Nodes.Keys.SelectMany(node => node.Backlog.Select(b => new Measurement<double>(
            Math.Max(0, (node.Now - b.OldestDueAt).TotalSeconds),
            new KeyValuePair<string, object?>(JobNameTag, b.JobName), new KeyValuePair<string, object?>(QueueNameTag, b.Queue)))),
        unit: "s",
        description: "How long the oldest Enqueued job has been due");
}

/// <summary>The <c>cronlyn-storage</c> health check: <c>Unhealthy</c> when the storage provider is unreachable.</summary>
internal sealed class CronlynStorageHealthCheck(IJobStorage storage) : IHealthCheck
{
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Any failure to reach the storage is the unhealthy result this check exists to report.")]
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

/// <summary>
/// A <c>cronlyn-job:&lt;name&gt;</c> health check: the registration's failure status (<c>Unhealthy</c>) when the job's last success is older than its
/// success window (or, with no success yet, when the job was first seeded or enqueued that long ago); <c>Degraded</c> when the last occurrence of a
/// recurring job did not run (skipped or expired), or an occurrence is more than a minute overdue with no execution (no node up); <c>Healthy</c> otherwise.
/// </summary>
internal sealed class CronlynJobHealthCheck(IJobStorage storage, TimeProvider clock, JobDefinition job) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var jobName = job.Name;
        if (await Engine.AlertRules.MissedDeadlineAsync(storage, job, now, cancellationToken) is { } missed)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, missed.Message);
        }

        if (job.Options.SuccessWindow is not { } window)
        {
            return HealthCheckResult.Healthy();
        }

        var lastSuccess = await FirstAsync(new JobQuery { JobName = jobName, States = [JobState.Succeeded], Limit = 1 }, cancellationToken);
        var recurring = await storage.GetRecurringJobAsync(jobName, cancellationToken);
        var since = lastSuccess?.FinishedAt
            ?? recurring?.CreatedAt
            ?? (await FirstAsync(new JobQuery { JobName = jobName, OldestFirst = true, Limit = 1 }, cancellationToken))?.CreatedAt;
        var data = new Dictionary<string, object>(StringComparer.Ordinal) { ["window"] = window };
        if (lastSuccess?.FinishedAt is { } succeededAt)
        {
            data["lastSuccess"] = succeededAt;
        }

        if (since is { } start && now - start > window)
        {
            return new HealthCheckResult(
                context.Registration.FailureStatus,
                lastSuccess is null
                    ? $"'{jobName}' has not succeeded since {start:O}, longer than its success window of {window}."
                    : $"'{jobName}' last succeeded at {start:O}, longer ago than its success window of {window}.",
                data: data);
        }

        if (recurring is { IsPaused: false })
        {
            var last = await FirstAsync(new JobQuery { RecurringJobName = jobName, Limit = 1 }, cancellationToken);
            if (last is { State: JobState.Skipped or JobState.Expired })
            {
                return HealthCheckResult.Degraded($"The last occurrence of '{jobName}' did not run: it is {last.State}.", data: data);
            }

            var next = Engine.CronSchedule.Parse(recurring.Cron, recurring.TimeZone).NextOccurrences(recurring.LastOccurrence ?? recurring.CreatedAt, 1);
            if (next.Count > 0 && now - next[0] > Engine.CronlynHostedService.MisfireThreshold)
            {
                return HealthCheckResult.Degraded($"The occurrence of '{jobName}' due at {next[0]:O} was missed: no node created it.", data: data);
            }
        }

        return HealthCheckResult.Healthy(data: data);
    }

    private async Task<JobExecution?> FirstAsync(JobQuery query, CancellationToken cancellationToken)
        => (await storage.QueryJobsAsync(query, cancellationToken)).Items is [var first, ..] ? first : null;
}

/// <summary>Explains why a job failed. Rule-based in <c>Cronlyn</c>; <c>Cronlyn.AI</c> replaces it with an LLM that writes from the same facts.</summary>
public interface IFailureExplainer
{
    /// <summary>Explains the failures of job <paramref name="jobId"/> from its attempts and logs.</summary>
    Task<FailureExplanation> ExplainAsync(JobId jobId, CancellationToken cancellationToken = default);
}

/// <summary>The same shape with or without an LLM.</summary>
public sealed record FailureExplanation
{
    /// <summary>What happened, in one or two sentences.</summary>
    public required string Summary { get; init; }

    /// <summary>The most likely cause of the failures.</summary>
    public required string ProbableCause { get; init; }

    /// <summary>What to do about it, most specific first.</summary>
    public required IReadOnlyList<string> SuggestedFixes { get; init; }

    /// <summary>The attempts the explanation is based on (the retry history).</summary>
    public required IReadOnlyList<JobAttempt> Attempts { get; init; }

    /// <summary>The log lines the explanation is based on, secrets redacted.</summary>
    public required IReadOnlyList<string> LogLines { get; init; }

    /// <summary>Failed attempts grouped by exception type.</summary>
    public IReadOnlyList<ErrorGroup> ErrorGroups { get; init; } = [];

    /// <summary>When the first failed attempt finished; null with no failure.</summary>
    public DateTimeOffset? FirstFailureAt { get; init; }

    /// <summary>When the last failed attempt finished; null with no failure.</summary>
    public DateTimeOffset? LastFailureAt { get; init; }

    /// <summary>True when an LLM wrote the explanation.</summary>
    public bool WrittenByModel { get; init; }
}

/// <summary>Failed attempts that share an exception type.</summary>
/// <param name="ExceptionType">The exception type, or <c>TimedOut</c> for attempts that ran past their timeout.</param>
/// <param name="Count">How many failed attempts are in the group.</param>
/// <param name="SampleMessage">The message of the group's last attempt, secrets redacted.</param>
public sealed record ErrorGroup(string ExceptionType, int Count, string? SampleMessage);

internal sealed class RuleBasedFailureExplainer(IJobStorage storage, SecretRedactor redactor) : IFailureExplainer
{
    internal IJobStorage Storage { get; } = storage;
    internal SecretRedactor Redactor { get; } = redactor;

    public async Task<FailureExplanation> ExplainAsync(JobId jobId, CancellationToken cancellationToken = default)
    {
        var job = await Storage.GetJobAsync(jobId, cancellationToken) ?? throw new InvalidOperationException($"Job {jobId} not found.");
        var attempts = await Storage.GetAttemptsAsync(jobId, cancellationToken);
        var logs = await Storage.GetLogsAsync(jobId, null, cancellationToken);
        var failed = attempts.Where(a => a.Outcome is AttemptOutcome.Failed or AttemptOutcome.TimedOut).ToList();
        var groups = failed
            .GroupBy(a => a.Outcome == AttemptOutcome.TimedOut ? "TimedOut" : a.ExceptionType ?? "Unknown", StringComparer.Ordinal)
            .Select(g => new ErrorGroup(g.Key, g.Count(), g.Last().ExceptionMessage is { } message ? Redactor.Redact(message) : null))
            .OrderByDescending(g => g.Count)
            .ToList();
        var main = groups.FirstOrDefault();
        var last = failed.LastOrDefault();

        return new FailureExplanation
        {
            Summary = failed.Count == 0
                ? $"'{job.JobName}' has no failed attempt; it is {job.State}."
                : $"'{job.JobName}' failed {failed.Count} of {attempts.Count} attempts and is {job.State}. Last error: {last!.ExceptionType}: {Redact(last.ExceptionMessage)}",
            ProbableCause = main is null
                ? job.ErrorCode is { } code ? $"Error {code}." : "No failure recorded."
                : $"{main.ExceptionType} on {main.Count} of {failed.Count} failed attempts: {main.SampleMessage}",
            SuggestedFixes = SuggestFixes(job, main),
            // The attempts leave Cronlyn too (explain_failure, an LLM's facts): their exception messages and stack traces are redacted.
            Attempts = [.. attempts.Select(a => a with { ExceptionMessage = RedactOrNull(a.ExceptionMessage), ExceptionDetails = RedactOrNull(a.ExceptionDetails) })],
            LogLines = [.. logs.Select(l => Redactor.Redact($"{l.Timestamp:O} [{l.Level}] {l.Message}{(l.Exception is null ? "" : " " + l.Exception)}"))],
            ErrorGroups = groups,
            FirstFailureAt = failed.FirstOrDefault()?.FinishedAt,
            LastFailureAt = last?.FinishedAt,
        };
    }

    private string Redact(string? text) => text is null ? "" : Redactor.Redact(text);

    private string? RedactOrNull(string? text) => text is null ? null : Redactor.Redact(text);

    private static List<string> SuggestFixes(JobExecution job, ErrorGroup? main)
    {
        var text = $"{job.ErrorCode} {main?.ExceptionType} {main?.SampleMessage}";
        var fixes = new List<string>();
        if (job.ErrorCode == CronlynErrorCodes.PayloadNoMigration)
        {
            fixes.Add("Register the missing payload migrations with job.MigratePayload, then replay the job.");
        }

        if (text.Contains("timeout", StringComparison.OrdinalIgnoreCase) || text.Contains("TimedOut", StringComparison.Ordinal))
        {
            fixes.Add("Check what the job waits on (database, remote service) and raise its timeout or speed up the slow call.");
        }

        if (text.Contains("Http", StringComparison.Ordinal) || text.Contains("Socket", StringComparison.Ordinal))
        {
            fixes.Add("Check that the remote service is reachable; the retry policy's backoff covers short outages.");
        }

        fixes.Add("Fix the cause shown in the exception and logs, then replay the job with IJobScheduler.RetryAsync.");
        return fixes;
    }
}

/// <summary>Replaces secrets (connection-string passwords, bearer tokens, API keys, plus <see cref="CronlynBuilder.Redaction"/>) with <c>[REDACTED]</c>.</summary>
internal sealed partial class SecretRedactor(IEnumerable<Regex> extraPatterns)
{
    /// <summary>The text a secret is replaced with.</summary>
    public const string Replacement = "[REDACTED]";

    // Secrets in key=value, key: value and JSON ("key": "value") form, in connection strings, query strings and headers. The key may be
    // part of a longer snake_case name (aws_secret_access_key, client_secret).
    // A quoted value is redacted up to its closing quote (or the end of the line), so "Password='a b;c'" leaks nothing.
    [SuppressMessage("Security", "MA0009:Regular expressions should not be vulnerable to Denial of Service attacks", Justification = "Linear patterns (no nested quantifiers); a match timeout would throw inside the redactor and lose or leak the text.")]
    [GeneratedRegex(@"(?<key>(?<![A-Za-z0-9])(?:password|pwd|passwd|secret|client[_-]?secret|api[_-]?key|apikey|access[_-]?key|access[_-]?token|refresh[_-]?token|id[_-]?token|token|auth[_-]?token|account[_-]?key|shared[_-]?access[_-]?key|private[_-]?key|sig)(?![A-Za-z0-9])[""']?\s*[=:]\s*)(?:(?<quote>[""'])(?:(?!\k<quote>)[^\r\n])*|[^;\s""'&,]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecret { get; }

    [SuppressMessage("Security", "MA0009:Regular expressions should not be vulnerable to Denial of Service attacks", Justification = "Linear patterns (no nested quantifiers); a match timeout would throw inside the redactor and lose or leak the text.")]
    [GeneratedRegex(@"(?<key>\bBearer\s+|\bAuthorization\s*[=:]\s*Basic\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Bearer { get; }

    // The password of a URL's user info: postgres://user:[REDACTED]@host.
    [SuppressMessage("Security", "MA0009:Regular expressions should not be vulnerable to Denial of Service attacks", Justification = "Linear patterns (no nested quantifiers); a match timeout would throw inside the redactor and lose or leak the text.")]
    [GeneratedRegex(@"(?<key>\b[a-z][a-z0-9+.\-]*://[^/\s:@]*:)[^@\s/]+(?=@)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPassword { get; }

    // Provider key formats (OpenAI/Anthropic-style sk-, AWS, GitHub, Slack, Google), Cronlyn API keys, JWTs, and Slack, Teams and Power Automate webhook URLs, wherever they appear.
    [SuppressMessage("Security", "MA0009:Regular expressions should not be vulnerable to Denial of Service attacks", Justification = "Linear patterns (no nested quantifiers); a match timeout would throw inside the redactor and lose or leak the text.")]
    [GeneratedRegex(@"\b(?:sk|pk|rk)-[A-Za-z0-9_\-]{16,}\b|\b(?:AKIA|ASIA)[0-9A-Z]{16}\b|\bgh[pousr]_[A-Za-z0-9]{36,}\b|\bgithub_pat_[A-Za-z0-9_]{22,}|\bxox[abprs]-[A-Za-z0-9\-]{10,}|\bAIza[0-9A-Za-z_\-]{35}|\bcrn_[A-Za-z0-9_\-]{32,}|\beyJ[A-Za-z0-9_\-]{5,}\.eyJ[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]*|hooks\.slack\.com/(?:services|workflows|triggers)/[A-Za-z0-9_/\-]+|[A-Za-z0-9\-]+\.webhook\.office\.com/[^\s""']+|[A-Za-z0-9\-.]+\.logic\.azure\.com[^\s""']*/workflows/[^\s""']+", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderKey { get; }

    internal IReadOnlyList<Regex> ExtraPatterns { get; } = [.. extraPatterns];

    /// <summary>
    /// Marks <paramref name="activity"/> as failed with <paramref name="exception"/>: the status description and the <c>exception</c> event's
    /// <c>exception.message</c> and <c>exception.stacktrace</c> are redacted, so a secret in the job's exception never reaches the traces.
    /// </summary>
    internal void RecordException(Activity? activity, Exception exception)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetStatus(ActivityStatusCode.Error, Redact(exception.Message));
        activity.AddException(exception, new TagList
        {
            { "exception.message", Redact(exception.Message) },
            { "exception.stacktrace", Redact(exception.ToString()) },
        });
    }

    /// <summary>
    /// <paramref name="exception"/> for Cronlyn's own log lines: the same text, secrets redacted (logging providers write <c>ToString()</c>).
    /// Its <c>ToString()</c> starts with the original exception type.
    /// </summary>
    internal Exception ForLogs(Exception exception) => new RedactedException(Redact(exception.Message), Redact(exception.ToString()));

    private sealed class RedactedException(string message, string text) : Exception(message)
    {
        public override string ToString() => text;
    }

    /// <summary>Returns <paramref name="text"/> with every secret it recognizes replaced with <see cref="Replacement"/>.</summary>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = KeyValueSecret.Replace(text, m => m.Groups["key"].Value + m.Groups["quote"].Value + Replacement);
        text = Bearer.Replace(text, m => m.Groups["key"].Value + Replacement);
        text = UrlPassword.Replace(text, m => m.Groups["key"].Value + Replacement);
        text = ProviderKey.Replace(text, Replacement);
        return ExtraPatterns.Aggregate(text, (current, pattern) => pattern.Replace(current, Replacement));
    }
}
