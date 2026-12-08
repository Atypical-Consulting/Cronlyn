namespace Cronlyn.Tests;

/// <summary>The edges of <see cref="CronlynCron"/> that CronPreview.feature does not state.</summary>
public class CronlynCronTests
{
    private static readonly DateTimeOffset After = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("H(99999999999-1) * * * *")]
    [InlineData("H/99999999999 * * * *")]
    [InlineData("H(5-1) * * * *")]
    public void TryParse_refuses_a_bad_H_form_without_throwing(string cron)
    {
        CronlynCron.TryParse(cron, null, out var error).ShouldBeFalse();
        error.ShouldNotBeNull().ShouldNotContain("(Parameter");
    }

    [Fact]
    public void TryParse_refuses_a_null_cron_with_the_empty_message()
    {
        CronlynCron.TryParse(null, null, out var error).ShouldBeFalse();
        error.ShouldBe("The cron expression is empty.");
    }

    [Fact]
    public void A_day_name_containing_an_H_is_not_an_H_form()
        => CronlynCron.GetNextOccurrences("0 9 * * THU", null, After, 1).ShouldBe([new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero)]);

    [Fact]
    public void GetNextOccurrences_reports_a_bad_H_form_as_an_ArgumentException()
        => Should.Throw<ArgumentException>(() => CronlynCron.GetNextOccurrences("H(99999999999-1) * * * *", null, After, 1)).ParamName.ShouldBe("cron");
}
