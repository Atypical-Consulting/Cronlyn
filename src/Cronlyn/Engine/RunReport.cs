using System.Globalization;

namespace Cronlyn.Engine;

/// <summary>Stores a run report (summary and named metrics) in the attempt's metadata, and reads it back.</summary>
internal static class RunReport
{
    internal const string SummaryKey = "cronlyn.summary";
    internal const string MetricPrefix = "cronlyn.metric.";
    internal const int MaxSummaryLength = 1000;
    internal const int MaxMetrics = 20;

    internal static void Validate(string jobName, IReadOnlyDictionary<string, double> metrics, string name, double value)
    {
        if (!JobTags.IsValidName(name))
        {
            throw new CronlynException(
                CronlynErrorCodes.InvalidRequest,
                $"The metric '{name}' of job '{jobName}' is refused: its name must have 1 to {JobTags.MaxKeyLength} letters, digits, '.', '_' or '-', and not start with '{JobTags.ReservedPrefix}'.",
                "Rename the metric.");
        }

        if (!double.IsFinite(value))
        {
            throw new CronlynException(CronlynErrorCodes.InvalidRequest, $"The metric '{name}' of job '{jobName}' is refused: its value must be a finite number.", "Record a finite number.");
        }

        if (!metrics.ContainsKey(name) && metrics.Count >= MaxMetrics)
        {
            throw new CronlynException(
                CronlynErrorCodes.InvalidRequest,
                $"The job '{jobName}' records more than {MaxMetrics} metrics: an attempt holds at most {MaxMetrics} metrics.",
                "Keep the metrics that matter, and put the rest in the summary.");
        }
    }

    internal static Dictionary<string, string>? ToMetadata(JobContext context, SecretRedactor redactor)
    {
        if (context.Summary is null && context.MetricValues.IsEmpty)
        {
            return null;
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (context.Summary is { } summary)
        {
            var redacted = redactor.Redact(summary);
            metadata[SummaryKey] = redacted.Length > MaxSummaryLength ? redacted[..MaxSummaryLength] : redacted;
        }

        foreach (var (name, value) in context.MetricValues)
        {
            metadata[MetricPrefix + name] = value.ToString("R", CultureInfo.InvariantCulture);
        }

        return metadata;
    }

    internal static IReadOnlyDictionary<string, double> MetricsOf(IReadOnlyDictionary<string, string> metadata)
    {
        var metrics = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
        {
            if (key.StartsWith(MetricPrefix, StringComparison.Ordinal) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                metrics[key[MetricPrefix.Length..]] = number;
            }
        }

        return metrics;
    }
}
