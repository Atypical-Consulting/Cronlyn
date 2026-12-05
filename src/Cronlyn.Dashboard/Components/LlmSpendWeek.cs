using Cronlyn.Engine;
using Cronlyn.Storage;

namespace Cronlyn.Dashboard.Internal;

/// <summary>
/// The estimated LLM spend of today and the 6 days before, per currency, for the Overview's tile and the LLM usage page: today read on every
/// load, the days before read once, since they no longer change.
/// </summary>
internal sealed class LlmSpendWeek
{
    private readonly Dictionary<DateTimeOffset, IReadOnlyList<(string Currency, decimal Amount)>> _past = [];

    /// <summary>Today first, then the 6 days before.</summary>
    public IReadOnlyList<(DateTimeOffset Day, IReadOnlyList<(string Currency, decimal Amount)> Amounts)> Days { get; private set; } = [];

    /// <summary>Every currency of the week, in the order they appear.</summary>
    public IReadOnlyList<string> Currencies { get; private set; } = [];

    public async Task LoadAsync(IJobStorage storage, DateTimeOffset now)
    {
        var today = LlmSpend.UtcDay(now);
        var days = new List<(DateTimeOffset, IReadOnlyList<(string, decimal)>)> { (today, await LlmSpend.ReadAsync(storage, today)) };
        for (var day = today.AddDays(-1); day > today.AddDays(-7); day = day.AddDays(-1))
        {
            if (!_past.TryGetValue(day, out var amounts))
            {
                _past[day] = amounts = await LlmSpend.ReadAsync(storage, day);
            }

            days.Add((day, amounts));
        }

        Days = days;
        Currencies = [.. days.SelectMany(d => d.Item2.Select(a => a.Item1)).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The amount of <paramref name="currency"/> in <paramref name="amounts"/>, 0 when absent.</summary>
    public static decimal AmountOf(IReadOnlyList<(string Currency, decimal Amount)> amounts, string currency)
        => amounts.FirstOrDefault(a => a.Currency == currency).Amount;
}
