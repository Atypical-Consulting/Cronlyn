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
}
