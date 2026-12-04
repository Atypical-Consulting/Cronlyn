// A NativeAOT app that enqueues one job, waits for it and prints "<job id> <state>" (read by the NativeAOT scenario).
using Cronlyn;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseInMemory();
    cronlyn.AddSendWelcomeEmailJob(job => job.Timeout = TimeSpan.FromSeconds(30));
});

using var host = builder.Build();
await host.StartAsync();

using (var scope = host.Services.CreateScope())
{
    var jobs = scope.ServiceProvider.GetRequiredService<IJobScheduler>();
    var id = await jobs.EnqueueAsync<SendWelcomeEmail>(new WelcomeEmailPayload(42, "ada@example.com", ["welcome"]));
    await jobs.WaitUntilIdleAsync();
    var job = await jobs.GetJobAsync(id);
    Console.WriteLine($"{id} {job?.State}");
}

await host.StopAsync();

public sealed record WelcomeEmailPayload(int UserId, string Email, IReadOnlyList<string> Tags);

[CronlynJob("send-welcome-email")]
public sealed class SendWelcomeEmail : IJob<WelcomeEmailPayload>
{
    public Task ExecuteAsync(WelcomeEmailPayload payload, JobContext context, CancellationToken cancellationToken)
        => payload is { UserId: 42, Email: "ada@example.com", Tags: ["welcome"] }
            ? Task.CompletedTask
            : throw new InvalidOperationException($"The payload did not round-trip: {payload}");
}
