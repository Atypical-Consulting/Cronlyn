using System.Globalization;
using Cronlyn.Storage;

namespace Cronlyn.Engine;

/// <summary>
/// The estimated spend of LLM calls per UTC day and currency, shared by all nodes: <c>Cronlyn.AI</c> adds each call to a priced model,
/// the dashboard reads it. Amounts are counters in millionths of the currency. Internal: visible to <c>Cronlyn.AI</c> and the dashboard.
/// </summary>
internal static class LlmSpend
{
    /// <summary>The attempt metadata keys of an attempt's estimated cost and its currency.</summary>
    public const string CostKey = "llm.cost", CurrencyKey = "llm.currency";

    private const string Scope = "cronlyn.ai";
    private const string CurrenciesKey = "spend:currencies";

    /// <summary>How long a day's total is kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(32);

    public static DateTimeOffset UtcDay(DateTimeOffset now) => new(now.UtcDateTime.Date, TimeSpan.Zero);

    public static long ToMicros(decimal amount) => (long)Math.Round(amount * 1_000_000m);

    /// <summary>An amount as stored in attempt metadata and shown in the dashboard: invariant culture, at most 6 decimals, no trailing zeros.</summary>
    public static string Format(decimal amount) => amount.ToString("0.######", CultureInfo.InvariantCulture);

    public static async Task AddAsync(IJobStorage storage, string currency, DateTimeOffset now, decimal amount, CancellationToken cancellationToken = default)
    {
        var day = UtcDay(now);
        await storage.IncrementCounterAsync(Key(currency, day), ToMicros(amount), day + Retention, cancellationToken);

        // ponytail: one read per priced call to keep the list of currencies; two nodes adding a new currency at the same instant can drop one
        // until its next call. A set in storage if that ever matters.
        var known = await storage.GetValueAsync(Scope, CurrenciesKey, cancellationToken);
        if (known is null || !known.Split(',').Contains(currency))
        {
            await storage.SetValueAsync(Scope, CurrenciesKey, known is null ? currency : $"{known},{currency}", null, cancellationToken);
        }
    }

    /// <summary>The spend of <paramref name="day"/> per currency, ordinal order; empty when no priced call was ever made.</summary>
    public static async Task<IReadOnlyList<(string Currency, decimal Amount)>> ReadAsync(IJobStorage storage, DateTimeOffset day, CancellationToken cancellationToken = default)
    {
        if (await storage.GetValueAsync(Scope, CurrenciesKey, cancellationToken) is not { } known)
        {
            return [];
        }

        var spend = new List<(string, decimal)>();
        foreach (var currency in known.Split(',').Order(StringComparer.Ordinal))
        {
            // A counter is read by adding 0, with the expiry its writer uses.
            var micros = await storage.IncrementCounterAsync(Key(currency, UtcDay(day)), 0, UtcDay(day) + Retention, cancellationToken);
            spend.Add((currency, micros / 1_000_000m));
        }

        return spend;
    }

    private static string Key(string currency, DateTimeOffset day) => $"{Scope}:spend:{currency}:{day:yyyyMMdd}";

    // ---------------------------------------------------------------- usage per UTC day, job and model alias (the dashboard's LLM usage page)

    /// <summary>How long a day's usage per job and model, budget hits and cost limits reached are kept.</summary>
    public static readonly TimeSpan UsageRetention = TimeSpan.FromDays(2);

    /// <summary>
    /// Adds one provider call to the counters of (UTC day, <paramref name="job"/>, <paramref name="model"/>): the call, its tokens and, for a
    /// priced model (<paramref name="currency"/> set), its estimated cost.
    /// </summary>
    public static async Task AddCallAsync(
        IJobStorage storage, string job, string model, DateTimeOffset now, long input, long output, string? currency, decimal cost, CancellationToken cancellationToken = default)
    {
        var day = UtcDay(now);
        var expires = day + UsageRetention;
        var row = UsageKey(day, job, model, currency);
        await storage.IncrementCounterAsync($"{row}:calls", 1, expires, cancellationToken);
        await storage.IncrementCounterAsync($"{row}:in", input, expires, cancellationToken);
        await storage.IncrementCounterAsync($"{row}:out", output, expires, cancellationToken);
        if (currency is not null)
        {
            await storage.IncrementCounterAsync($"{row}:cost", ToMicros(cost), expires, cancellationToken);
        }

        // ponytail: the day's (job, model, currency) list is one value, read on every call; two nodes adding a new row at the same instant can
        // drop one until its next call, like the currency list above. A set in storage if that ever matters.
        await AddLineAsync(storage, day, "rows", string.Join('\t', job, model, currency ?? ""), keepFields: 3, cancellationToken);
    }

    /// <summary>Records that <paramref name="job"/> stopped at its token budget: the tokens used and the budget, the job's last hit of the UTC day.</summary>
    public static Task BudgetExceededAsync(IJobStorage storage, string job, DateTimeOffset now, long used, long limit, CancellationToken cancellationToken = default)
        => AddLineAsync(storage, UtcDay(now), "budgets", string.Create(CultureInfo.InvariantCulture, $"{job}\t{used}\t{limit}"), keepFields: 1, cancellationToken);

    /// <summary>Records that <paramref name="queue"/> reached its daily cost limit on the UTC day of <paramref name="now"/>.</summary>
    public static Task CostLimitReachedAsync(IJobStorage storage, string queue, DateTimeOffset now, decimal limit, string currency, CancellationToken cancellationToken = default)
        => AddLineAsync(storage, UtcDay(now), "limits", $"{queue}\t{Format(limit)}\t{currency}", keepFields: 1, cancellationToken);

    /// <summary>The usage of <paramref name="day"/>: one row per job, model and currency, the budget hits per job and the limits reached per queue.</summary>
    public static async Task<LlmUsage> ReadUsageAsync(IJobStorage storage, DateTimeOffset day, CancellationToken cancellationToken = default)
    {
        day = UtcDay(day);
        var expires = day + UsageRetention;
        var rows = new List<LlmUsageRow>();
        foreach (var fields in await LinesAsync(storage, day, "rows", cancellationToken))
        {
            var currency = fields[2].Length == 0 ? null : fields[2];
            var row = UsageKey(day, fields[0], fields[1], currency);
            rows.Add(new LlmUsageRow(
                fields[0],
                fields[1],
                currency,
                await storage.IncrementCounterAsync($"{row}:calls", 0, expires, cancellationToken),
                await storage.IncrementCounterAsync($"{row}:in", 0, expires, cancellationToken),
                await storage.IncrementCounterAsync($"{row}:out", 0, expires, cancellationToken),
                currency is null ? 0 : await storage.IncrementCounterAsync($"{row}:cost", 0, expires, cancellationToken) / 1_000_000m));
        }

        var budgets = (await LinesAsync(storage, day, "budgets", cancellationToken)).ToDictionary(
            f => f[0], f => (long.Parse(f[1], CultureInfo.InvariantCulture), long.Parse(f[2], CultureInfo.InvariantCulture)), StringComparer.Ordinal);
        var limits = (await LinesAsync(storage, day, "limits", cancellationToken)).ToDictionary(
            f => f[0], f => (decimal.Parse(f[1], CultureInfo.InvariantCulture), f[2]), StringComparer.Ordinal);
        return new LlmUsage(rows, budgets, limits);
    }

    private static string UsageKey(DateTimeOffset day, string job, string model, string? currency) => $"{Scope}:usage:{day:yyyyMMdd}:{job}:{model}:{currency}";

    /// <summary>Adds a tab-separated line to a list of the day, replacing the line whose first <paramref name="keepFields"/> fields are the same.</summary>
    private static async Task AddLineAsync(IJobStorage storage, DateTimeOffset day, string list, string line, int keepFields, CancellationToken cancellationToken)
    {
        var key = $"usage:{day:yyyyMMdd}:{list}";
        var known = await storage.GetValueAsync(Scope, key, cancellationToken);
        var lines = known?.Split('\n').ToList() ?? [];
        if (lines.Contains(line, StringComparer.Ordinal))
        {
            return;
        }

        var identity = string.Join('\t', line.Split('\t').Take(keepFields));
        lines.RemoveAll(l => string.Join('\t', l.Split('\t').Take(keepFields)) == identity);
        lines.Add(line);
        await storage.SetValueAsync(Scope, key, string.Join('\n', lines), day + UsageRetention, cancellationToken);
    }

    private static async Task<IEnumerable<string[]>> LinesAsync(IJobStorage storage, DateTimeOffset day, string list, CancellationToken cancellationToken)
        => await storage.GetValueAsync(Scope, $"usage:{day:yyyyMMdd}:{list}", cancellationToken) is { Length: > 0 } value
            ? value.Split('\n').Select(l => l.Split('\t'))
            : [];
}

/// <summary>The LLM usage of one UTC day (internal, read by the dashboard's LLM usage page).</summary>
/// <param name="Rows">One row per job, model alias and currency.</param>
/// <param name="BudgetHits">Per job that stopped at its token budget: the tokens used and the budget.</param>
/// <param name="LimitsReached">Per queue that reached its daily cost limit: the limit and its currency.</param>
internal sealed record LlmUsage(
    IReadOnlyList<LlmUsageRow> Rows,
    IReadOnlyDictionary<string, (long Used, long Limit)> BudgetHits,
    IReadOnlyDictionary<string, (decimal Limit, string Currency)> LimitsReached);

/// <summary>A job's calls to one model alias on one UTC day; <see cref="Currency"/> is null for a model without a price (no cost).</summary>
internal sealed record LlmUsageRow(string Job, string Model, string? Currency, long Calls, long InputTokens, long OutputTokens, decimal Cost);
