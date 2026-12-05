// Cronlyn benchmarks. See benchmarks/README.md.
//   micro [BenchmarkDotNet args]   e.g. micro --filter *StorageBenchmarks*   (CRONLYN_BENCH_PROVIDERS=PostgreSQL,Redis to restrict)
//   load key=value...              e.g. load provider=PostgreSQL nodes=4 jobs=3000 ms=10
//   compare key=value...           e.g. compare lib=Hangfire scenario=latency   (lib: Cronlyn, Hangfire, Quartz.NET, TickerQ; scenario: enqueue, latency)
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using Cronlyn.Benchmarks;

if (args.Length == 0 || args[0] is not ("micro" or "load" or "compare"))
{
    Console.Error.WriteLine("usage: micro [BenchmarkDotNet args] | load provider=PostgreSQL nodes=4 jobs=3000 ms=10 | compare lib=Cronlyn scenario=enqueue [see benchmarks/README.md]");
    return 2;
}

if (args[0] == "load")
{
    return await LoadHarness.RunAsync(args[1..]);
}

if (args[0] == "compare")
{
    return await CompareHarness.RunAsync(args[1..]);
}

BenchmarkSwitcher.FromAssembly(typeof(StorageBenchmarks).Assembly).Run(args[1..], BenchConfigs.Base);
return 0;

namespace Cronlyn.Benchmarks
{
    internal static class BenchConfigs
    {
        public static string Results => Path.Combine(LoadHarness.RepositoryRoot, "benchmarks", "results");

        /// <summary>In process (the database containers are shared by every case), JSON and GitHub Markdown under benchmarks/results/micro.</summary>
        public static IConfig Base => ManualConfig.CreateEmpty()
            .AddColumnProvider(DefaultColumnProviders.Instance)
            .AddLogger(BenchmarkDotNet.Loggers.ConsoleLogger.Default)
            .AddExporter(JsonExporter.Full, MarkdownExporter.GitHub)
            .WithArtifactsPath(Path.Combine(Results, "micro"))
            .WithOptions(ConfigOptions.JoinSummary | ConfigOptions.DisableLogFile);
    }

    public sealed class StorageConfig : ManualConfig
    {
        // Each iteration refills the queue first (IterationSetup), so one invocation per iteration.
        public StorageConfig() => AddJob(Job.Default.WithToolchain(InProcessEmitToolchain.Instance)
            .WithInvocationCount(1).WithUnrollFactor(1).WithWarmupCount(3).WithIterationCount(15).WithId("storage"));
    }

    public sealed class CpuConfig : ManualConfig
    {
        public CpuConfig() => AddJob(Job.ShortRun.WithToolchain(InProcessEmitToolchain.Instance).WithId("cpu"));
    }
}
