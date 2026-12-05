namespace Cronlyn.Tests;

/// <summary>docs/execution.md "Why didn't my job run?": the findings of a diagnosis.</summary>
public class DiagnosisTests
{
    /// <summary>Regression: a postponed execution was also reported as NotDueYet, which only repeats the due time the Postponed finding states.</summary>
    [Fact]
    public async Task A_postponed_execution_is_reported_as_postponed_only()
    {
        await using var host = await TestHost.StartAsync(cronlyn =>
        {
            cronlyn.AddCalendar("closed", calendar => calendar.Between(new TimeOnly(9, 0), new TimeOnly(12, 0)));
            cronlyn.AddJob<Hourly>("hourly", job => job.PostponeOn("closed"));
        });

        var id = await host.Jobs.EnqueueAsync<Hourly>(cancellationToken: TestContext.Current.CancellationToken);
        var diagnosis = (await host.Jobs.DiagnoseAsync(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();

        diagnosis.Findings.Select(f => f.Check).ShouldBe([DiagnosisCheck.Postponed]);
        diagnosis.Findings[0].Message.ShouldBe(
            "The execution is postponed from 2026-12-04T10:00:00.0000000+00:00 to 2026-12-04T12:00:00.0000000+00:00: 09:00-12:00 in calendar 'closed'.");
    }
}
