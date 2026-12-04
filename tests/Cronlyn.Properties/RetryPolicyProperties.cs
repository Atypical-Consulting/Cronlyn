using CsCheck;

namespace Cronlyn.Properties;

public class RetryPolicyProperties
{
    private static readonly Gen<RetryPolicy> Policies =
        Gen.Select(Gen.Int[1, 10], Gen.Long[1, TimeSpan.TicksPerHour], Gen.Double[0, 1],
            (attempts, ticks, jitter) => RetryPolicy.Exponential(attempts, TimeSpan.FromTicks(ticks), jitter));

    private static readonly Gen<double> Random01 = Gen.Double[0, 0.999999];

    private static void Near(TimeSpan expected, TimeSpan actual) => actual.ShouldBeInRange(expected - TimeSpan.FromTicks(2), expected + TimeSpan.FromTicks(2));

    private static TimeSpan Base(RetryPolicy policy, int failedAttempt) => policy.InitialDelay * Math.Pow(2, failedAttempt - 1);

    [Fact]
    public void Every_delay_stays_within_the_jitter_band_around_the_exponential_base() =>
        Gen.Select(Policies, Gen.Int[1, 12], Random01).Sample((policy, attempt, random) =>
        {
            var delay = policy.GetDelay(attempt, random);
            var baseDelay = Base(policy, attempt);
            var tolerance = TimeSpan.FromTicks(2);
            delay.ShouldBeInRange(baseDelay * (1 - policy.Jitter) - tolerance, baseDelay * (1 + policy.Jitter) + tolerance);
        });

    [Fact]
    public void Without_jitter_each_delay_doubles_the_previous_one() =>
        Gen.Select(Gen.Long[1, TimeSpan.TicksPerMinute], Gen.Int[1, 10], Random01).Sample((ticks, attempt, random) =>
        {
            var policy = RetryPolicy.Exponential(5, TimeSpan.FromTicks(ticks));
            (policy.GetDelay(1, random)).ShouldBe(TimeSpan.FromTicks(ticks));
            (policy.GetDelay(attempt + 1, random)).ShouldBe(policy.GetDelay(attempt, random) * 2);
        });

    [Fact]
    public void The_delay_grows_with_the_random_value_and_is_the_base_in_the_middle() =>
        Gen.Select(Policies, Gen.Int[1, 8], Random01, Random01).Sample((policy, attempt, r1, r2) =>
        {
            var (low, high) = r1 <= r2 ? (r1, r2) : (r2, r1);
            (policy.GetDelay(attempt, low) <= policy.GetDelay(attempt, high)).ShouldBeTrue();
            (policy.GetDelay(attempt, 0.5)).ShouldBe(Base(policy, attempt));
        });

    [Fact]
    public void Jitter_spans_the_whole_band() =>
        Gen.Select(Gen.Double[0.01, 1], Gen.Int[1, 6]).Sample((jitter, attempt) =>
        {
            var policy = RetryPolicy.Exponential(3, TimeSpan.FromSeconds(10), jitter);
            var baseDelay = Base(policy, attempt);
            Near(baseDelay * (1 - jitter), policy.GetDelay(attempt, 0));
            Near(baseDelay * (1 + jitter), policy.GetDelay(attempt, 1));
        });

    [Fact]
    public void Exponential_keeps_its_arguments_and_rejects_invalid_ones() =>
        Gen.Select(Gen.Int[1, 100], Gen.Long[0, TimeSpan.TicksPerDay], Gen.Double[0, 5]).Sample((attempts, ticks, jitter) =>
        {
            var policy = RetryPolicy.Exponential(attempts, TimeSpan.FromTicks(ticks), jitter);
            ((policy.Attempts, policy.InitialDelay, policy.Jitter)).ShouldBe((attempts, TimeSpan.FromTicks(ticks), jitter));
            Should.Throw<ArgumentOutOfRangeException>(() => RetryPolicy.Exponential(1 - attempts, TimeSpan.FromTicks(ticks), jitter));
            Should.Throw<ArgumentOutOfRangeException>(() => RetryPolicy.Exponential(attempts, TimeSpan.FromTicks(ticks), -jitter - 0.001));
        });
}
