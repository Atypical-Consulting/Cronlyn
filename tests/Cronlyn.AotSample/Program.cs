// A NativeAOT app that enqueues one job, waits for it and prints "<job id> <state>" (read by the NativeAOT scenario).
using Cronlyn;
using Cronlyn.AotSample;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddCronlyn(cronlyn =>
{
    cronlyn.UseInMemory();
    cronlyn.AddSendWelcomeEmailJob(job =>
    {
        job.Timeout = TimeSpan.FromSeconds(30);
        job.RunOnWebhook("welcome", hook => hook.VerifyHmac("X-Signature", "aot-sample-secret", HmacEncoding.Hex)); // trimmed and AOT-compiled too
        job.RunOnPoll(TimeSpan.FromHours(1), (poll, ct) => Task.FromResult(Enumerable.Empty<PollItem<WelcomeEmailPayload>>())); // never due while the sample runs
    });
    cronlyn.AddPython();
    cronlyn.AddPythonJob("python-report", Path.Combine(AppContext.BaseDirectory, "report.py"));
    cronlyn.AddNodeJs();
    cronlyn.AddNodeJsJob("node-report", Path.Combine(AppContext.BaseDirectory, "report.mjs"));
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
