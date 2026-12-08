using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>JobBuilderInTests.feature: a job's configuring delegate applied to a job builder made in a test source (no InternalsVisibleTo).</summary>
[Binding]
public sealed class JobBuilderInTestsSteps(CronlynTestContext context)
{
    private const string Payload = "public sealed record WelcomeEmailPayload(int UserId);";

    private string _builderType = "JobBuilder";
    private bool _hasDelegate;
    private Dictionary<string, string> _values = [];
    private Action<JobBuilder>? _registrationDelegate;
    private JobBuilder? _testBuilder;

    [Given(@"^a test source that creates a new JobBuilder$")]
    public void GivenATestSourceThatCreatesABuilder() => AddProbe();

    [Given(@"^a test source whose delegate sets MaxConcurrency 1, Overlap ""BufferOne"", Misfire ""Skip"", a retry policy of 3 attempts from 10 seconds and a timeout of 30 minutes$")]
    public void GivenADelegate()
    {
        _hasDelegate = true;
        context.Sources.Add("""
            public static class JobOptions
            {
                public static void Configure(JobBuilder job)
                {
                    job.MaxConcurrency = 1;
                    job.Overlap = OverlapPolicy.BufferOne;
                    job.Misfire = MisfirePolicy.Skip;
                    job.Retry = RetryPolicy.Exponential(attempts: 3, initialDelay: TimeSpan.FromSeconds(10));
                    job.Timeout = TimeSpan.FromMinutes(30);
                }
            }
            """);
    }

    [Given(@"^the test source applies the delegate to a new JobBuilder$")]
    public void GivenTheSourceAppliesTheDelegate() => AddProbe();

    [Given(@"^a test source whose delegate for a JobBuilder<WelcomeEmailPayload> sets Queue ""emails"" and PayloadVersion 2$")]
    public void GivenAPayloadDelegate()
    {
        _hasDelegate = true;
        _builderType = "JobBuilder<WelcomeEmailPayload>";
        context.Sources.Add("""
            public static class JobOptions
            {
                public static void Configure(JobBuilder<WelcomeEmailPayload> job)
                {
                    job.Queue = "emails";
                    job.PayloadVersion = 2;
                }
            }
            """);
    }

    [Given(@"^the test source applies the delegate to a new JobBuilder<WelcomeEmailPayload>$")]
    public void GivenTheSourceAppliesThePayloadDelegate() => AddProbe();

    [Then(@"^the build succeeds$")]
    public void ThenTheBuildSucceeds()
    {
        var outcome = context.Compilation.ShouldNotBeNull();
        outcome.Succeeded.ShouldBeTrue(string.Join("\n", outcome.Messages));
        _values = Run(outcome);
    }

    [Then(@"^the builder's Misfire is ""(\w+)"", its Overlap is ""(\w+)"" and its Retry has (\d+) attempts from (\d+) seconds with (\d+)% jitter$")]
    public void ThenDefaults(string misfire, string overlap, int attempts, int seconds, int jitterPercent)
        => Check(("Misfire", misfire), ("Overlap", overlap), ("RetryAttempts", $"{attempts}"), ("RetryInitialSeconds", $"{seconds}"), ("RetryJitter", $"{jitterPercent / 100.0}"));

    [Then(@"^its MaxConcurrency, Timeout, Queue and TimeToLive are null$")]
    public void ThenNullDefaults() => Check(("MaxConcurrency", "null"), ("Timeout", "null"), ("Queue", "null"), ("TimeToLive", "null"));

    [Then(@"^the builder's MaxConcurrency is (\d+), its Overlap is ""(\w+)"" and its Misfire is ""(\w+)""$")]
    public void ThenPolicies(int maxConcurrency, string overlap, string misfire)
        => Check(("MaxConcurrency", $"{maxConcurrency}"), ("Overlap", overlap), ("Misfire", misfire));

    [Then(@"^its Retry has (\d+) attempts from (\d+) seconds$")]
    public void ThenRetry(int attempts, int seconds) => Check(("RetryAttempts", $"{attempts}"), ("RetryInitialSeconds", $"{seconds}"));

    [Then(@"^its Timeout is (\d+) minutes$")]
    public void ThenTimeout(int minutes) => Check(("Timeout", $"{minutes * 60}"));

    [Then(@"^the builder's Queue is ""(\w+)"" and its PayloadVersion is (\d+)$")]
    public void ThenQueueAndVersion(string queue, int version) => Check(("Queue", queue), ("PayloadVersion", $"{version}"));

    [Given(@"^the registration delegate of ""([^""]+)"" sets Overlap ""BufferOne""$")]
    public void GivenTheRegistrationDelegate(string name)
    {
        _registrationDelegate = job => job.Overlap = OverlapPolicy.BufferOne;
        context.RegisterJob(name, job => _registrationDelegate(job));
    }

    [When(@"^the application starts with that delegate passed to AddSendWelcomeEmailJob$")]
    public Task WhenTheApplicationStartsWithTheDelegate() => context.EnsureStartedAsync();

    [When(@"^the same delegate is applied to a new JobBuilder$")]
    public void WhenTheSameDelegateIsApplied()
    {
        _testBuilder = new JobBuilder();
        _registrationDelegate.ShouldNotBeNull()(_testBuilder);
    }

    [Then(@"^both have the Overlap ""BufferOne""$")]
    public void ThenBothHaveTheOverlap()
    {
        var registered = context.Nodes[0].Host.Services.GetRequiredService<JobRegistry>().Find("send-welcome-email").ShouldNotBeNull();
        registered.Options.Overlap.ShouldBe(OverlapPolicy.BufferOne);
        _testBuilder.ShouldNotBeNull().Overlap.ShouldBe(OverlapPolicy.BufferOne);
    }

    private void Check(params (string Key, string Expected)[] expected)
    {
        foreach (var (key, value) in expected)
        {
            _values[key].ShouldBe(value, key);
        }
    }

    private void AddProbe()
    {
        var apply = _hasDelegate ? "JobOptions.Configure(job);" : string.Empty;
        context.Sources.Add($$"""
            {{Payload}}

            public static class Probe
            {
                public static Dictionary<string, string> Run()
                {
                    var job = new {{_builderType}}();
                    {{apply}}
                    static string Show(object? value) => value switch
                    {
                        null => "null",
                        TimeSpan span => span.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        double number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        _ => value.ToString()!,
                    };

                    return new Dictionary<string, string>
                    {
                        ["Misfire"] = Show(job.Misfire),
                        ["Overlap"] = Show(job.Overlap),
                        ["RetryAttempts"] = Show(job.Retry.Attempts),
                        ["RetryInitialSeconds"] = Show(job.Retry.InitialDelay),
                        ["RetryJitter"] = Show(job.Retry.Jitter),
                        ["MaxConcurrency"] = Show(job.MaxConcurrency),
                        ["Timeout"] = Show(job.Timeout),
                        ["Queue"] = Show(job.Queue),
                        ["TimeToLive"] = Show(job.TimeToLive),
                        ["PayloadVersion"] = Show(job.PayloadVersion),
                    };
                }
            }
            """);
    }

    /// <summary>Emits the compiled test project and runs <c>Probe.Run()</c> from it.</summary>
    private static Dictionary<string, string> Run(CompilationOutcome outcome)
    {
        using var stream = new MemoryStream();
        outcome.Compilation.Emit(stream).Success.ShouldBeTrue();
        stream.Position = 0;
        var loadContext = new AssemblyLoadContext("TestProject", isCollectible: true);
        try
        {
            var probe = loadContext.LoadFromStream(stream).GetType("Probe").ShouldNotBeNull();
            return (Dictionary<string, string>)probe.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        }
        finally
        {
            loadContext.Unload();
        }
    }
}
