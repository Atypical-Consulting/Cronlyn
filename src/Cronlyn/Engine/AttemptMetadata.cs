using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Cronlyn.Engine;

/// <summary>
/// Values a job or a middleware adds to the current attempt's <see cref="JobAttempt.Metadata"/> (in practice <c>Cronlyn.AI</c>: model, token
/// usage, fallback). The engine merges <see cref="Get"/> into <see cref="Storage.AttemptCompletion.AttemptMetadata"/>, whatever the outcome.
/// Internal: visible to <c>Cronlyn.AI</c> only.
/// </summary>
internal static class AttemptMetadata
{
    private static readonly ConditionalWeakTable<JobContext, ConcurrentDictionary<string, string>> Values = [];

    public static void Set(JobContext context, string key, string value) => Values.GetOrCreateValue(context)[key] = value;

    public static IReadOnlyDictionary<string, string>? Get(JobContext context)
        => Values.TryGetValue(context, out var values) ? new Dictionary<string, string>(values, StringComparer.Ordinal) : null;
}
