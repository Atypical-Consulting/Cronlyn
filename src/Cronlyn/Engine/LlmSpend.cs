using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
        var id = Encode(job, model, currency);
        var row = RowKey(day, id);
        await storage.IncrementCounterAsync($"{row}:calls", 1, expires, cancellationToken);
        await storage.IncrementCounterAsync($"{row}:in", input, expires, cancellationToken);
        await storage.IncrementCounterAsync($"{row}:out", output, expires, cancellationToken);
        if (currency is not null)
        {
            await storage.IncrementCounterAsync($"{row}:cost", ToMicros(cost), expires, cancellationToken);
        }

        await AddEntryAsync(storage, day, "rows", id, cancellationToken);
    }

    /// <summary>Records that <paramref name="job"/> stopped at its token budget: the tokens used and the budget, the job's last hit of the UTC day.</summary>
    public static async Task BudgetExceededAsync(IJobStorage storage, string job, DateTimeOffset now, long used, long limit, CancellationToken cancellationToken = default)
    {
        var day = UtcDay(now);
        var id = Encode(job);
        await storage.SetValueAsync(Scope, DataKey(day, "budgets", id), string.Create(CultureInfo.InvariantCulture, $"{used}:{limit}"), day + UsageRetention, cancellationToken);
        await AddEntryAsync(storage, day, "budgets", id, cancellationToken);
    }

    /// <summary>Records that <paramref name="queue"/> reached its daily cost limit on the UTC day of <paramref name="now"/>.</summary>
    public static async Task CostLimitReachedAsync(IJobStorage storage, string queue, DateTimeOffset now, decimal limit, string currency, CancellationToken cancellationToken = default)
    {
        var day = UtcDay(now);
        var id = Encode(queue);
        await storage.SetValueAsync(Scope, DataKey(day, "limits", id), Encode(Format(limit), currency), day + UsageRetention, cancellationToken);
        await AddEntryAsync(storage, day, "limits", id, cancellationToken);
    }

    /// <summary>The usage of <paramref name="day"/>: one row per job, model and currency, the budget hits per job and the limits reached per queue.</summary>
    public static async Task<LlmUsage> ReadUsageAsync(IJobStorage storage, DateTimeOffset day, CancellationToken cancellationToken = default)
    {
        day = UtcDay(day);
        var expires = day + UsageRetention;
        var rows = new List<LlmUsageRow>();
        foreach (var id in await EntriesAsync(storage, day, "rows", cancellationToken))
        {
            var fields = Decode(id);
            var currency = fields[2].Length == 0 ? null : fields[2];
            var row = RowKey(day, id);
            rows.Add(new LlmUsageRow(
                fields[0],
                fields[1],
                currency,
                await storage.IncrementCounterAsync($"{row}:calls", 0, expires, cancellationToken),
                await storage.IncrementCounterAsync($"{row}:in", 0, expires, cancellationToken),
                await storage.IncrementCounterAsync($"{row}:out", 0, expires, cancellationToken),
                currency is null ? 0 : await storage.IncrementCounterAsync($"{row}:cost", 0, expires, cancellationToken) / 1_000_000m));
        }

        var budgets = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        foreach (var id in await EntriesAsync(storage, day, "budgets", cancellationToken))
        {
            if (await storage.GetValueAsync(Scope, DataKey(day, "budgets", id), cancellationToken) is { } data)
            {
                var hit = data.Split(':');
                budgets[Decode(id)[0]] = (long.Parse(hit[0], CultureInfo.InvariantCulture), long.Parse(hit[1], CultureInfo.InvariantCulture));
            }
        }

        var limits = new Dictionary<string, (decimal, string)>(StringComparer.Ordinal);
        foreach (var id in await EntriesAsync(storage, day, "limits", cancellationToken))
        {
            if (await storage.GetValueAsync(Scope, DataKey(day, "limits", id), cancellationToken) is { } data)
            {
                var limit = Decode(data);
                limits[Decode(id)[0]] = (decimal.Parse(limit[0], CultureInfo.InvariantCulture), limit[1]);
            }
        }

        return new LlmUsage(rows, budgets, limits);
    }

    // Each list of the day (rows, budgets, limits) is a set of entries written once, never read, changed and written back, so two nodes never
    // drop each other's: a counter claims an entry for its identity, another numbers it, and the numbered value holds the identity. An entry's
    // identity is its fields, each percent-encoded, joined by ':'; keys hold its SHA-256, so a colon, a tab or a long name changes nothing.
    // ponytail: a node that stops between the claim and the write of the numbered value loses that entry until the next UTC day.

    private static string Encode(params string?[] fields) => string.Join(':', fields.Select(f => Uri.EscapeDataString(f ?? "")));

    private static string[] Decode(string id) => [.. id.Split(':').Select(Uri.UnescapeDataString)];

    private static string Hash(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private static string RowKey(DateTimeOffset day, string id) => $"{Scope}:usage:{day:yyyyMMdd}:row:{Hash(id)}";

    private static string DataKey(DateTimeOffset day, string list, string id) => $"usage:{day:yyyyMMdd}:{list}:data:{Hash(id)}";

    /// <summary>Adds <paramref name="id"/> to a list of the day, once, whichever node gets there first.</summary>
    private static async Task AddEntryAsync(IJobStorage storage, DateTimeOffset day, string list, string id, CancellationToken cancellationToken)
    {
        var expires = day + UsageRetention;
        if (await storage.IncrementCounterAsync($"{Scope}:usage:{day:yyyyMMdd}:{list}:claim:{Hash(id)}", 1, expires, cancellationToken) != 1)
        {
            return;
        }

        var slot = await storage.IncrementCounterAsync($"{Scope}:usage:{day:yyyyMMdd}:{list}:count", 1, expires, cancellationToken);
        await storage.SetValueAsync(Scope, string.Create(CultureInfo.InvariantCulture, $"usage:{day:yyyyMMdd}:{list}:{slot}"), id, expires, cancellationToken);
    }

    /// <summary>The identities of a list of the day, in the order they were added.</summary>
    private static async Task<List<string>> EntriesAsync(IJobStorage storage, DateTimeOffset day, string list, CancellationToken cancellationToken)
    {
        var count = await storage.IncrementCounterAsync($"{Scope}:usage:{day:yyyyMMdd}:{list}:count", 0, day + UsageRetention, cancellationToken);
        var ids = new List<string>();
        for (var slot = 1; slot <= count; slot++)
        {
            if (await storage.GetValueAsync(Scope, string.Create(CultureInfo.InvariantCulture, $"usage:{day:yyyyMMdd}:{list}:{slot}"), cancellationToken) is { } id)
            {
                ids.Add(id);
            }
        }

        return ids;
    }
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
