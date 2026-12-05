// TickerQ's side of the scheduler comparison, run by `compare lib=TickerQ` in Cronlyn.Benchmarks (see benchmarks/README.md):
//   dotnet Cronlyn.Benchmarks.TickerQ.dll <enqueue|latency>   with the database in CRONLYN_COMPARE_CONNECTION
// Prints its log, then the measurement as one JSON line, last.
using System.Text.Json;
using Cronlyn.Benchmarks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TickerQ.DependencyInjection;
using TickerQ.EntityFrameworkCore.DbContextFactory;
using TickerQ.EntityFrameworkCore.DependencyInjection;
using TickerQ.Utilities;
using TickerQ.Utilities.Base;
using TickerQ.Utilities.Entities;
using TickerQ.Utilities.Interfaces.Managers;

var connection = Environment.GetEnvironmentVariable("CRONLYN_COMPARE_CONNECTION");
if (args.Length != 1 || args[0] is not ("enqueue" or "latency") || string.IsNullOrEmpty(connection))
{
    Console.Error.WriteLine("usage: CRONLYN_COMPARE_CONNECTION=<PostgreSQL> Cronlyn.Benchmarks.TickerQ <enqueue|latency>");
    return 2;
}

await using var contender = new TickerQContender();
var measured = await CompareScenarios.MeasureAsync(contender, connection, args[0]);
Console.WriteLine(JsonSerializer.Serialize(measured));
return 0;

namespace Cronlyn.Benchmarks
{
    internal sealed class TickerQContender : Contender
    {
        private IHost? _host;
        private ITimeTickerManager<TimeTickerEntity>? _manager;

        public override string Version => VersionOf(typeof(TickerQServiceExtensions));

        public override async Task StartAsync(string connection, bool server)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Services.AddTickerQ(options =>
            {
                options.AddOperationalStore(ef => ef.UseTickerQDbContext<TickerQDbContext>(db => db.UseNpgsql(connection)));
                if (server)
                {
                    options.ConfigureScheduler(scheduler => scheduler.MaxConcurrency = CompareScenarios.Workers);
                }
                else
                {
                    // A client stores jobs without running them: TickerQ's queue-only mode.
                    options.DisableBackgroundServices();
                }
            });
            _host = builder.Build();

            // The tables, from TickerQ's EF Core model (its documentation creates them with an EF Core migration).
            await using (var scope = _host.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<TickerQDbContext>().Database.EnsureCreatedAsync();
            }

            _host.UseTickerQ();
            await _host.StartAsync();
            _manager = _host.Services.GetRequiredService<ITimeTickerManager<TimeTickerEntity>>();
        }

        public override async Task EnqueueAsync(int id)
        {
            var result = await _manager!.AddAsync(new TimeTickerEntity
            {
                Function = nameof(TickerQNoOp),
                ExecutionTime = DateTime.UtcNow,
                Request = TickerHelper.CreateTickerRequest(id),
            });
            if (!result.IsSucceeded)
            {
                throw new InvalidOperationException("TickerQ did not store the job.", result.Exception);
            }
        }

        public override async ValueTask DisposeAsync()
        {
            if (_host is not null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }
        }
    }

    public sealed class TickerQNoOp
    {
        [TickerFunction(nameof(TickerQNoOp))]
        public Task RunAsync(TickerFunctionContext<int> context, CancellationToken cancellationToken)
        {
            Probe.Started(context.Request);
            return Task.CompletedTask;
        }
    }
}
