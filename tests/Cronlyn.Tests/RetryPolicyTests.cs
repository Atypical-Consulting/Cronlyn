namespace Cronlyn.Tests;

public class RetryPolicyTests
{
    private static void Near(TimeSpan expected, TimeSpan actual) => actual.ShouldBeInRange(expected - TimeSpan.FromTicks(2), expected + TimeSpan.FromTicks(2));

    /// <summary>InitialDelay × 2^(attempt − 1) × (1 + Jitter × (2r − 1)), r the random value in [0, 1).</summary>
    [Theory]
    [InlineData(1, 0.0, 5)]
    [InlineData(1, 0.5, 10)]
    [InlineData(1, 1.0, 15)]
    [InlineData(3, 0.0, 20)]
    [InlineData(3, 0.5, 40)]
    [InlineData(4, 0.75, 100)]
    public void The_delay_doubles_per_attempt_within_the_jitter_band(int failedAttempt, double random, int seconds) =>
        Near(TimeSpan.FromSeconds(seconds), RetryPolicy.Exponential(5, TimeSpan.FromSeconds(10), 0.5).GetDelay(failedAttempt, random));

    [Fact]
    public void Without_jitter_the_random_value_does_not_matter()
    {
        var policy = RetryPolicy.Exponential(5, TimeSpan.FromSeconds(3));
        policy.Jitter.ShouldBe(0);
        policy.GetDelay(1, 0.9).ShouldBe(TimeSpan.FromSeconds(3));
        policy.GetDelay(2, 0.1).ShouldBe(TimeSpan.FromSeconds(6));
        policy.GetDelay(5, 0.99).ShouldBe(TimeSpan.FromSeconds(48));
    }

    [Fact]
    public void Exponential_keeps_its_arguments_and_rejects_invalid_ones()
    {
        var policy = RetryPolicy.Exponential(1, TimeSpan.Zero, 0);
        (policy.Attempts, policy.InitialDelay, policy.Jitter).ShouldBe((1, TimeSpan.Zero, 0.0));
        RetryPolicy.Exponential(7, TimeSpan.FromMinutes(1), 2.5).Jitter.ShouldBe(2.5);
        Should.Throw<ArgumentOutOfRangeException>(() => RetryPolicy.Exponential(0, TimeSpan.FromSeconds(1)));
        Should.Throw<ArgumentOutOfRangeException>(() => RetryPolicy.Exponential(3, TimeSpan.FromSeconds(1), -0.001));
    }

    [Fact]
    public void The_default_is_5_attempts_exponential_from_2_seconds_with_20_percent_jitter()
    {
        var policy = RetryPolicy.Default;
        policy.Attempts.ShouldBe(5);
        policy.InitialDelay.ShouldBe(TimeSpan.FromSeconds(2));
        policy.Jitter.ShouldBe(0.2);
        policy.NonRetryableExceptions.ShouldBeEmpty();

        // docs/execution.md: "the first delay is between 1.6 and 2.4 seconds".
        Near(TimeSpan.FromSeconds(1.6), policy.GetDelay(1, 0));
        Near(TimeSpan.FromSeconds(2.4), policy.GetDelay(1, 1));
        (policy.GetDelay(4, 0.5)).ShouldBe(TimeSpan.FromSeconds(16));
    }

    [Fact]
    public void DoNotRetry_stops_on_the_type_and_its_subtypes_only_and_leaves_the_original_unchanged()
    {
        var original = RetryPolicy.Exponential(4, TimeSpan.FromSeconds(3), 0.1);
        var policy = original.DoNotRetry<ArgumentException>().DoNotRetry<TimeoutException>();

        (policy.ShouldRetry(new ArgumentException())).ShouldBeFalse();
        (policy.ShouldRetry(new ArgumentNullException())).ShouldBeFalse();
        (policy.ShouldRetry(new TimeoutException())).ShouldBeFalse();
        (policy.ShouldRetry(new InvalidOperationException())).ShouldBeTrue();
        (policy.ShouldRetry(new Exception())).ShouldBeTrue();
        ((policy.Attempts, policy.InitialDelay, policy.Jitter)).ShouldBe((4, TimeSpan.FromSeconds(3), 0.1));
        policy.NonRetryableExceptions.ShouldBe([typeof(ArgumentException), typeof(TimeoutException)]);

        original.NonRetryableExceptions.ShouldBeEmpty();
        (original.ShouldRetry(new ArgumentException())).ShouldBeTrue();
    }
    [Fact]
    public void Intervals_follows_the_list_and_repeats_the_last_delay_without_jitter()
    {
        var policy = RetryPolicy.Intervals(5, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30));
        (policy.Attempts, policy.InitialDelay, policy.Jitter).ShouldBe((5, TimeSpan.FromMinutes(1), 0.0));
        policy.Delays.ShouldBe([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)]);
        policy.GetDelay(1, 0.9).ShouldBe(TimeSpan.FromMinutes(1));
        policy.GetDelay(2, 0.9).ShouldBe(TimeSpan.FromMinutes(5));
        policy.GetDelay(3, 0.9).ShouldBe(TimeSpan.FromMinutes(30));
        policy.GetDelay(4, 0.9).ShouldBe(TimeSpan.FromMinutes(30));
        RetryPolicy.Exponential(3, TimeSpan.FromSeconds(1)).Delays.ShouldBeNull();
    }

    [Fact]
    public void DoNotRetry_keeps_the_list_of_delays()
    {
        var policy = RetryPolicy.Intervals(3, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)).DoNotRetry<TimeoutException>();
        policy.Delays.ShouldBe([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)]);
        policy.GetDelay(3, 0).ShouldBe(TimeSpan.FromSeconds(20));
        (policy.ShouldRetry(new TimeoutException())).ShouldBeFalse();
    }

    [Fact]
    public void A_list_of_delays_cannot_be_changed_through_Delays_and_survives_WithoutDoNotRetry()
    {
        var policy = RetryPolicy.Intervals(3, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)).DoNotRetry<TimeoutException>();
        (policy.Delays is TimeSpan[]).ShouldBeFalse();
        var copy = policy.WithoutDoNotRetry();
        copy.Attempts.ShouldBe(3);
        copy.Delays.ShouldBeSameAs(policy.Delays);
        copy.GetDelay(2, 0).ShouldBe(TimeSpan.FromSeconds(20));
        (copy.ShouldRetry(new TimeoutException())).ShouldBeTrue();
    }

    [Fact]
    public void Intervals_rejects_no_attempt_no_delay_and_a_negative_delay()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => RetryPolicy.Intervals(0, TimeSpan.FromMinutes(1))).ParamName.ShouldBe("attempts");
        Should.Throw<ArgumentOutOfRangeException>(() => RetryPolicy.Intervals(3)).ParamName.ShouldBe("delays");
        Should.Throw<ArgumentOutOfRangeException>(() => RetryPolicy.Intervals(3, TimeSpan.FromSeconds(-1))).ParamName.ShouldBe("delays");
        RetryPolicy.Intervals(1, TimeSpan.Zero).GetDelay(1, 0).ShouldBe(TimeSpan.Zero);
    }
}
