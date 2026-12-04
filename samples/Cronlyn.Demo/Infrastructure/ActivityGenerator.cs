namespace Cronlyn.Demo;

/// <summary>
/// Keeps the dashboard busy: round 0 of every demo at startup, then one demo at a time, in turn, at <c>Demo:ActivityPerMinute</c>
/// (20 by default, 0 turns the background activity off). Every job it creates goes through the public Cronlyn API.
/// </summary>
public sealed class ActivityGenerator(
    IReadOnlyList<IDemo> demos,
    IServiceScopeFactory scopes,
    IHostApplicationLifetime lifetime,
    IConfiguration configuration,
    ILogger<ActivityGenerator> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!await StartedAsync(stoppingToken))
        {
            return;
        }

        foreach (var demo in demos)
        {
            await RunAsync(demo, 0, stoppingToken);
        }

        var perMinute = configuration.GetValue("Demo:ActivityPerMinute", 20.0);
        if (perMinute <= 0)
        {
            logger.LogInformation("Background activity is off (Demo:ActivityPerMinute = 0).");
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1 / perMinute));
        for (var tick = 0; await timer.WaitForNextTickAsync(stoppingToken); tick++)
        {
            await RunAsync(demos[tick % demos.Count], 1 + tick / demos.Count, stoppingToken);
        }
    }

    private async Task RunAsync(IDemo demo, int round, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await demo.RunAsync(new DemoRound(scope.ServiceProvider, round), stoppingToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A demo that cannot seed its activity must not stop the others.
            logger.LogWarning(exception, "Demo '{Demo}' failed to seed round {Round}.", demo.Info.Title, round);
        }
    }

    private async Task<bool> StartedAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource();
        using var _ = lifetime.ApplicationStarted.Register(started.SetResult);
        using var __ = stoppingToken.Register(started.SetCanceled);
        try
        {
            await started.Task;
            return true;
        }
        catch (TaskCanceledException)
        {
            return false;
        }
    }
}
