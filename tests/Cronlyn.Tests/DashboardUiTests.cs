using Cronlyn.Dashboard.Internal;

namespace Cronlyn.Tests;

/// <summary>docs/dashboard.md: counts in metric form with one decimal, amounts written one way on every page.</summary>
public class DashboardUiTests
{
    /// <summary>Values whose decimal rounds up past 9 read "5.10k" or "9.10k" before the fix.</summary>
    [Theory]
    [InlineData(0, "0")]
    [InlineData(999, "999")]
    [InlineData(-999, "-999")]
    [InlineData(1000, "1.0k")]
    [InlineData(1200, "1.2k")]
    [InlineData(2403, "2.4k")]
    [InlineData(5049, "5.0k")]
    [InlineData(5050, "5.1k")]
    [InlineData(5099, "5.1k")]
    [InlineData(5100, "5.1k")]
    [InlineData(9999, "10.0k")]
    [InlineData(999_960, "1.0M")]
    [InlineData(490_163, "490.2k")]
    [InlineData(1_250_000, "1.3M")]
    [InlineData(-5099, "-5.1k")]
    public void Metric_writes_one_decimal_rounded_once(long value, string expected) => Ui.Metric(value).ShouldBe(expected);

    [Theory]
    [InlineData("0", "0")]
    [InlineData("0.009", "0.0090")]
    [InlineData("0.3066", "0.3066")]
    [InlineData("0.12", "0.1200")]
    [InlineData("41.2", "41.20")]
    public void Money_writes_4_decimals_under_1_and_2_from_1(string amount, string expected)
        => Ui.Money(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)).ShouldBe(expected);
}
