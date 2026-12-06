using Cronlyn.Storage;

namespace Cronlyn.Tests;

/// <summary>The resume id of the job event stream and the attempt metadata a failure stores for it (docs/api.md "Event stream").</summary>
public class JobChangesTests
{
    private static readonly JobId Id = new(Guid.Parse("0193a4c27e1b7d3a9a514c2f0e6b8d11"));

    [Fact]
    public void A_cursor_reads_back_from_its_text()
    {
        var cursor = new JobChangeCursor(1764925205000, Id, 2, JobEventKind.Started);

        (JobChangeCursor.TryParse(cursor.Format(), out var parsed), parsed).ShouldBe((true, cursor));
    }

    [Theory]
    [InlineData("1764925205000.0193a4c27e1b7d3a9a514c2f0e6b8d11.1.STARTED")]
    [InlineData("1764925205000.0193a4c27e1b7d3a9a514c2f0e6b8d11.1.started")]
    [InlineData("1764925205000.0193a4c27e1b7d3a9a514c2f0e6b8d11.1")]
    [InlineData("1764925205000.not-a-guid.1.Started")]
    public void Only_the_exact_text_of_a_cursor_parses(string text) => JobChangeCursor.TryParse(text, out _).ShouldBeFalse();

    [Fact]
    public void Changes_at_the_same_time_of_the_same_job_are_ordered_by_attempt_then_kind()
    {
        var started = new JobChangeCursor(1764925205000, Id, 1, JobEventKind.Started);
        var succeeded = started with { Kind = JobEventKind.Succeeded };

        (started < succeeded, succeeded < started with { Attempt = 2 }, succeeded > started).ShouldBe((true, true, true));
    }

    [Fact]
    public void A_success_stores_only_its_own_metadata()
        => JobChanges.MetadataOf(Completion(AttemptOutcome.Succeeded, JobState.Succeeded)).ShouldBeNull();

    [Fact]
    public void A_retried_failure_stores_its_end_event_and_next_attempt_with_its_own_metadata()
    {
        var completion = Completion(AttemptOutcome.Failed, JobState.Scheduled) with
        {
            NextDueAt = new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero),
            AttemptMetadata = new Dictionary<string, string> { ["model"] = "small" },
        };

        JobChanges.MetadataOf(completion).ShouldBe(new Dictionary<string, string>
        {
            ["model"] = "small",
            [JobChanges.EndKey] = "RetryScheduled",
            [JobChanges.NextAttemptKey] = "2026-12-04T10:05:00.0000000+00:00",
        }, ignoreOrder: true);
    }

    private static AttemptCompletion Completion(AttemptOutcome outcome, JobState state)
        => new() { Outcome = outcome, NewState = state, FinishedAt = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero) };
}
