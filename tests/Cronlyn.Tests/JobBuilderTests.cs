namespace Cronlyn.Tests;

public class JobBuilderTests
{
    private sealed record Report(string Region);

    [Fact]
    public void A_chain_of_options_keeps_the_payload_type()
    {
        // Each option returns the builder it was called on: RunOn with a payload (JobBuilder<T> only) compiles after any of them.
        var job = new JobBuilder<Report>()
            .RateLimit(10, TimeSpan.FromMinutes(1))
            .RequireRole("reports")
            .RequireSuccessWithin(TimeSpan.FromDays(1))
            .SkipOn(new DateOnly(2026, 12, 25))
            .SkipOn("holidays")
            .RunOn("0 1 * * *", payload: new Report("eu"));

        (job.ExecutionRateLimit, job.RequiredRoles.Single(), job.SuccessWindow).ShouldBe(((10, TimeSpan.FromMinutes(1)), "reports", TimeSpan.FromDays(1)));
        (job.SkipDates.Dates.Single(), job.SkipCalendars.Single()).ShouldBe((new DateOnly(2026, 12, 25), "holidays"));
    }
}
