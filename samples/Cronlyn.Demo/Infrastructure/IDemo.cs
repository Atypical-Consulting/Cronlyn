namespace Cronlyn.Demo;

/// <summary>One demo: the jobs it registers, the activity it seeds, and what the home page says about it.</summary>
public interface IDemo
{
    DemoInfo Info { get; }

    /// <summary>Registers the demo's jobs (and any service they need) inside <c>AddCronlyn</c>.</summary>
    void Register(CronlynBuilder cronlyn);

    /// <summary>Round 0 runs once at startup; after that the activity generator calls each demo in turn.</summary>
    Task RunAsync(DemoRound round, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>What the last round observed (return values of Cronlyn calls), shown under the demo on the home page.</summary>
    IReadOnlyList<string> Facts => [];

    /// <summary>Endpoints the demo needs, if any.</summary>
    void Map(WebApplication app)
    {
    }
}

/// <param name="Title">The feature.</param>
/// <param name="Shows">What the demo does, in one or two sentences.</param>
/// <param name="WhereToLook">Where the result is visible.</param>
/// <param name="Jobs">The job names it uses: the home page links each one to its dashboard page and shows its latest states.</param>
public sealed record DemoInfo(string Title, string Shows, string WhereToLook, params string[] Jobs);

/// <summary>A scope for one round of a demo.</summary>
public sealed record DemoRound(IServiceProvider Services, int Number)
{
    public IJobScheduler Jobs => Services.GetRequiredService<IJobScheduler>();
}

/// <summary>A group of demos on the home page.</summary>
public sealed record DemoArea(string Name, string Summary, params IDemo[] Demos);
