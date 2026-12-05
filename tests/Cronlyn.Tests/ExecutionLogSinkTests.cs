using Cronlyn.Engine;
using Cronlyn.Storage;
using Cronlyn.Testing;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Tests;

/// <summary>The log lines of an execution, as the engine flushes them to storage (docs/observability.md "Execution logs").</summary>
public class ExecutionLogSinkTests
{
    [Fact]
    public void Every_line_of_an_execution_carries_the_job_id_name_and_attempt()
    {
        var id = JobId.New(TimeProvider.System);

        new JobLogScope(id, "report", 2).ShouldBe([new("JobId", id.ToString()), new("JobName", "report"), new("Attempt", 2)]);
    }

    [Fact]
    public async Task A_refused_flush_keeps_its_lines_for_the_next_one_in_order()
    {
        var clock = new TestClock(TestHost.Start);
        var sink = new ExecutionLogSink(JobId.New(clock), 1, clock);
        var appended = new List<string>();
        var calls = 0;
        var storage = StorageProxy.Create(new InMemoryJobStorage(), (method, args) => method.Name != nameof(IJobStorage.AppendLogsAsync)
            ? null
            : ++calls == 1
                ? Task.FromException(new IOException("storage unavailable"))
                : Record((IReadOnlyList<ExecutionLogEntry>)args[0]!));
        var ct = TestContext.Current.CancellationToken;

        sink.Add(LogLevel.Information, "import", "first", null);
        sink.Add(LogLevel.Error, "import", "second", null);
        await Should.ThrowAsync<IOException>(() => sink.FlushAsync(storage, ct));
        sink.Add(LogLevel.Information, "import", "third", null);
        await sink.FlushAsync(storage, ct);
        await sink.FlushAsync(storage, ct);

        appended.ShouldBe(["first", "second", "third"]);
        calls.ShouldBe(2); // the last flush had nothing to send

        Task Record(IReadOnlyList<ExecutionLogEntry> batch)
        {
            appended.AddRange(batch.Select(e => e.Message));
            return Task.CompletedTask;
        }
    }
}
