namespace Cronlyn.Engine;

/// <summary>The rules of job tags and of run-report metric names.</summary>
internal static class JobTags
{
    internal const int MaxTags = 20;
    internal const int MaxKeyLength = 64;
    internal const int MaxValueLength = 200;
    internal const string ReservedPrefix = "cronlyn.";

    // Decides whether a tag looks like a secret, with the built-in patterns only (user patterns apply to what Cronlyn shows).
    private static readonly SecretRedactor Redactor = new([]);

    internal static IReadOnlyDictionary<string, string>? Validate(string jobName, IReadOnlyDictionary<string, string>? tags)
    {
        if (tags is null || tags.Count == 0)
        {
            return null;
        }

        if (tags.Count > MaxTags)
        {
            throw TooMany(jobName);
        }

        foreach (var (key, value) in tags)
        {
            ValidateOne(jobName, key, value);
        }

        return new Dictionary<string, string>(tags, StringComparer.Ordinal);
    }

    internal static void ValidateOne(string jobName, string key, string value)
    {
        if (!IsValidName(key))
        {
            throw Invalid(jobName, key, $"its key must have 1 to {MaxKeyLength} letters, digits, '.', '_' or '-', and not start with '{ReservedPrefix}'");
        }

        if (string.IsNullOrEmpty(value) || value.Length > MaxValueLength || value.Any(char.IsControl))
        {
            throw Invalid(jobName, key, $"its value must have 1 to {MaxValueLength} characters and no control character");
        }

        var pair = $"{key}={value}";
        if (!string.Equals(Redactor.Redact(pair), pair, StringComparison.Ordinal))
        {
            throw Invalid(jobName, key, "it looks like a secret, and tags are shown to every reader");
        }
    }

    internal static bool IsValidName(string? name)
        => !string.IsNullOrEmpty(name)
            && name.Length <= MaxKeyLength
            && !name.StartsWith(ReservedPrefix, StringComparison.Ordinal)
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    internal static CronlynException TooMany(string jobName) => new(
        CronlynErrorCodes.InvalidRequest,
        $"The job '{jobName}' has more than {MaxTags} tags: a job holds at most {MaxTags} tags.",
        "Keep the tags that identify the job (an order, a customer) and put the rest in the payload.");

    private static CronlynException Invalid(string jobName, string key, string reason) => new(
        CronlynErrorCodes.InvalidRequest,
        $"The tag '{key}' of job '{jobName}' is refused: {reason}.",
        "Fix the tag, or put the value in the payload, which is not shown to every reader.");
}
