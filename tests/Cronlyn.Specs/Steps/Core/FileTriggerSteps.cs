using System.Collections.Concurrent;
using System.Text.Json;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Reqnroll.UnitTestProvider;

namespace Cronlyn.Specs.Steps.Core;

/// <summary>What the <c>parse-invoices</c> jobs of a scenario saw, and how they fail: shared by every node.</summary>
public sealed class FileRuns
{
    /// <summary>The <see cref="IncomingFile.FullPath"/> of each attempt, and whether the file was there, in attempt order.</summary>
    public ConcurrentQueue<(string Path, bool Exists)> Attempts { get; } = new();

    public bool FailFirstAttempt { get; set; }

    public bool AlwaysThrow { get; set; }
}

/// <summary>A job that reads its file's path, and fails as the scenario says.</summary>
public sealed class ParseFileJob(FileRuns runs) : IJob<IncomingFile>
{
    public Task ExecuteAsync(IncomingFile payload, JobContext context, CancellationToken cancellationToken)
    {
        runs.Attempts.Enqueue((payload.FullPath, File.Exists(payload.FullPath)));
        return runs.AlwaysThrow || (runs.FailFirstAttempt && context.Attempt == 1)
            ? throw new InvalidOperationException("The invoice file could not be parsed.")
            : Task.CompletedTask;
    }
}

/// <summary>FileTriggers.feature: <c>job.RunOnFiles</c> on a real temporary folder per scenario, under the scenario's FakeTimeProvider.</summary>
[Binding]
[Scope(Feature = "File triggers")]
public sealed class FileTriggerSteps(CronlynTestContext context, IUnitTestRuntimeProvider runtime) : IDisposable
{
    private const string Job = "parse-invoices";

    private readonly FileRuns _runs = new();
    private readonly string _inbox = Path.Combine(Path.GetTempPath(), "cronlyn-inbox-" + Guid.NewGuid().ToString("N"));
    private AfterFile _afterSuccess = AfterFile.Move;

    private string WorkFolder => Path.Combine(_inbox, ".cronlyn", "work");

    private string DoneFolder => Path.Combine(_inbox, "done");

    public void Dispose()
    {
        if (Directory.Exists(_inbox))
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_inbox, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Directory.Delete(_inbox, recursive: true);
        }
    }

    // ---------------------------------------------------------------- setup

    [Given(@"^an empty inbox folder$")]
    public void GivenAnEmptyInbox()
    {
        Directory.CreateDirectory(_inbox);
        context.ServiceConfiguration.Add(services => services.AddSingleton(_runs));
    }

    [Given(@"^the job ""([^""]+)"" takes an IncomingFile and runs on the files ""([^""]+)"" in the inbox$")]
    public void GivenTheJobRunsOnTheInbox(string job, string pattern) => AddFileJob(job, _inbox, pattern);

    [Given(@"^the job ""([^""]+)"" takes an IncomingFile and runs on the files ""([^""]+)"" in ""([^""]+)""$")]
    public void GivenTheJobRunsOnAFolder(string job, string pattern, string folder) => AddFileJob(job, folder, pattern);

    [Given(@"^the job ""[^""]+"" deletes its files after success$")]
    public void GivenDeleteAfterSuccess() => _afterSuccess = AfterFile.Delete;

    [Given(@"^the file ""([^""]+)"" of (\d+) bytes is written to the inbox$")]
    public void GivenTheFileOfBytes(string name, int length) => Write(name, length);

    [Given(@"^the file ""([^""]+)"" is written to the inbox$")]
    [When(@"^a new ""([^""]+)"" is written to the inbox$")]
    public void GivenTheFile(string name) => Write(name, 10);

    [Given(@"^the files ""([^""]+)"", ""([^""]+)"", ""([^""]+)"", ""([^""]+)"" and ""([^""]+)"" are written to the inbox$")]
    public void GivenTheFiles(string a, string b, string c, string d, string e)
    {
        foreach (var name in new[] { a, b, c, d, e })
        {
            Write(name, 10);
        }
    }

    [Given(@"^30 seconds later it has grown to (\d+) bytes$")]
    public async Task GivenItHasGrown(int length)
    {
        await context.AdvanceAsync(TimeSpan.FromSeconds(30));
        Write(Directory.GetFiles(_inbox).ShouldHaveSingleItem(), length);
    }

    [Given(@"^""[^""]+"" fails its first attempt$")]
    public void GivenFailsFirstAttempt() => _runs.FailFirstAttempt = true;

    [Given(@"^""[^""]+"" throws on every attempt$")]
    public void GivenThrowsAlways() => _runs.AlwaysThrow = true;

    [Given(@"^the file ""([^""]+)"" was processed and moved to ""done""$")]
    public async Task GivenProcessed(string name)
    {
        Write(name, 10);
        await context.AdvanceAsync(TimeSpan.FromSeconds(60));
        File.Exists(Path.Combine(DoneFolder, name)).ShouldBeTrue();
    }

    [Given(@"^(\d+) nodes run the job ""[^""]+"" on the same inbox$")]
    public void GivenNodes(int count) => context.NodeCount = count;

    [Given(@"^the file ""([^""]+)"" was renamed into the work folder but its job was never enqueued$")]
    public void GivenAnOrphanClaim(string name)
    {
        Directory.CreateDirectory(WorkFolder);
        File.WriteAllBytes(Path.Combine(WorkFolder, $"{Guid.NewGuid():N}-{name}"), new byte[10]);
    }

    [Given(@"^the ""done"" folder cannot be created$")]
    public void GivenDoneCannotBeCreated() => File.WriteAllBytes(DoneFolder, []); // a file where the folder should be

    [Given(@"^the inbox is read-only$")]
    public void GivenReadOnly()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            runtime.TestIgnore("A read-only folder needs Unix permissions and a user other than root.");
            return;
        }

        File.SetUnixFileMode(_inbox, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    // ---------------------------------------------------------------- time and operations

    [When(@"^(\d+) (?:more )?seconds pass$")]
    public Task WhenSecondsPass(int seconds) => context.AdvanceAsync(TimeSpan.FromSeconds(seconds));

    [When(@"^(\d+) minutes pass$")]
    public Task WhenMinutesPass(int minutes) => context.AdvanceAsync(TimeSpan.FromMinutes(minutes));

    [When(@"^(\d+) seconds pass and (?:the new ""[^""]+"" job runs|the ""[^""]+"" job runs)$")]
    public Task WhenTheJobRuns(int seconds) => context.AdvanceAsync(TimeSpan.FromSeconds(seconds));

    [When(@"^(\d+) seconds pass and (?:every retry of ""[^""]+"" is due|the ""[^""]+"" job is dead-lettered)$")]
    public async Task WhenEveryRetryIsDue(int seconds)
    {
        await context.AdvanceAsync(TimeSpan.FromSeconds(seconds));
        await context.RunPendingAsync();
    }

    [When(@"^""([^""]+)"" stops throwing and the job is replayed$")]
    public async Task WhenReplayed(string job)
    {
        _runs.AlwaysThrow = false;
        (await context.Scheduler.RetryAsync((await JobsAsync(job)).ShouldHaveSingleItem().Id)).ShouldBeTrue();
        await context.WaitUntilIdleAsync();
    }

    // Scoped, so it wins over the shared step, which lets the start's exception propagate.
    [When(@"^the application starts$")]
    public async Task WhenTheApplicationStarts()
    {
        try
        {
            await context.EnsureStartedAsync();
        }
        catch (CronlynException exception)
        {
            context.LastException = exception;
        }
    }

    /// <summary>What the engine's daily retention does once the jobs are older than <c>Retention</c>: the states are the engine's.</summary>
    [When(@"^retention deletes the finished jobs$")]
    public async Task WhenRetentionDeletes()
    {
        await context.JobStorage.PurgeFinishedJobsAsync(
            context.Clock.GetUtcNow().AddMinutes(1), [JobState.Succeeded, JobState.Skipped, JobState.Expired, JobState.Cancelled]);
        (await JobsAsync(Job)).ShouldBeEmpty();
    }

    // ---------------------------------------------------------------- jobs

    [Then(@"^no ""([^""]+)"" job exists$")]
    public async Task ThenNoJob(string job) => (await JobsAsync(job)).ShouldBeEmpty();

    [Then(@"^(\d+) ""([^""]+)"" jobs? exists?$")]
    public async Task ThenJobsExist(int count, string job) => (await JobsAsync(job)).Count.ShouldBe(count);

    [Then(@"^1 ""([^""]+)"" job exists, whose payload names ""([^""]+)""$")]
    public async Task ThenOneJobNames(string job, string name)
        => Payload((await JobsAsync(job)).ShouldHaveSingleItem()).Name.ShouldBe(name);

    [Then(@"^1 ""([^""]+)"" job exists, whose payload names ""([^""]+)"" with the length (\d+)$")]
    public async Task ThenOneJobNamesWithLength(string job, string name, long length)
    {
        var file = Payload((await JobsAsync(job)).ShouldHaveSingleItem());
        file.Name.ShouldBe(name);
        file.Length.ShouldBe(length);
    }

    [Then(@"^5 ""([^""]+)"" jobs exist, one per file$")]
    public async Task ThenOnePerFile(string job)
    {
        string[] expected = ["a.csv", "b.csv", "c.csv", "d.csv", "e.csv"];
        (await JobsAsync(job)).Select(j => Payload(j).Name).Order(StringComparer.Ordinal).ShouldBe(expected);
    }

    [Then(@"^the job ""([^""]+)"" is ""([^""]+)""$")]
    public async Task ThenTheJobIs(string job, string state)
        => (await JobsAsync(job)).ShouldHaveSingleItem().State.ShouldBe(Enum.Parse<JobState>(state));

    [Then(@"^both attempts of ""[^""]+"" read the same full path, under ""\.cronlyn/work""$")]
    public void ThenBothAttemptsReadTheSamePath()
    {
        _runs.Attempts.Count.ShouldBe(2);
        _runs.Attempts.Select(a => a.Path).Distinct().ShouldHaveSingleItem().ShouldStartWith(Path.GetFullPath(WorkFolder) + Path.DirectorySeparatorChar);
        _runs.Attempts.ShouldAllBe(a => a.Exists);
    }

    [Then(@"^the last execution of ""([^""]+)"" is dead-lettered with ""([^""]+)"" naming the inbox and the missing write permission$")]
    public async Task ThenThePollIsDeadLettered(string job, string code)
    {
        var execution = (await JobsAsync(job)).OrderBy(j => j.CreatedAt).Last();
        execution.State.ShouldBe(JobState.DeadLettered);
        execution.ErrorCode.ShouldBe(code);
        (await context.JobStorage.GetAttemptsAsync(execution.Id)).ShouldHaveSingleItem().ExceptionMessage
            .ShouldBe($"The folder '{_inbox}' cannot be written to: each file is moved into '.cronlyn/work' before its job runs.");
    }

    [Then(@"^startup fails with ""([^""]+)"" naming the folder ""([^""]+)"" and the job ""([^""]+)""$")]
    public void ThenStartupFails(string code, string folder, string job)
    {
        var exception = context.LastException.ShouldBeOfType<CronlynException>();
        exception.Code.ShouldBe(code);
        exception.Message.ShouldBe($"The folder '{folder}' of the job '{job}' does not exist.");
    }

    [Then(@"^2 more minutes pass without a new ""([^""]+)"" job$")]
    public async Task ThenNoNewJob(string job)
    {
        await context.AdvanceAsync(TimeSpan.FromMinutes(2));
        (await JobsAsync(job)).Count.ShouldBe(1);
    }

    [Then(@"^""[^""]+"" ran once$")]
    public void ThenRanOnce() => _runs.Attempts.Count.ShouldBe(1);

    // ---------------------------------------------------------------- files

    [Then(@"^the work folder holds 1 file$")]
    public void ThenTheWorkFolderHoldsOneFile() => Directory.GetFiles(WorkFolder).ShouldHaveSingleItem();

    [Then(@"^""([^""]+)"" is no longer in the inbox$")]
    public void ThenNotInTheInbox(string name) => File.Exists(Path.Combine(_inbox, name)).ShouldBeFalse();

    [Then(@"^""([^""]+)"" is in the ""done"" folder of the inbox$")]
    public void ThenInDone(string name) => File.Exists(Path.Combine(DoneFolder, name)).ShouldBeTrue();

    [Then(@"^the work folder is empty$")]
    public void ThenTheWorkFolderIsEmpty() => Directory.GetFiles(WorkFolder).ShouldBeEmpty();

    [Then(@"^""([^""]+)"" is in neither the inbox, the work folder nor the ""done"" folder$")]
    public void ThenDeleted(string name)
    {
        File.Exists(Path.Combine(_inbox, name)).ShouldBeFalse();
        Directory.GetFiles(WorkFolder).ShouldBeEmpty();
        Directory.Exists(DoneFolder).ShouldBeFalse();
    }

    [Then(@"^""([^""]+)"" is still at the path in the job's payload$")]
    public async Task ThenStillAtThePayloadPath(string name)
    {
        var file = Payload((await JobsAsync(Job)).ShouldHaveSingleItem());
        file.Name.ShouldBe(name);
        File.Exists(file.FullPath).ShouldBeTrue();
    }

    [Then(@"^the ""done"" folder holds 2 files whose names start with ""([^""]+)""$")]
    public void ThenDoneHoldsTwo(string prefix)
    {
        var files = Directory.GetFiles(DoneFolder).Select(Path.GetFileName).ToList();
        files.Count.ShouldBe(2);
        files.ShouldAllBe(f => f!.StartsWith(prefix, StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- helpers

    private void AddFileJob(string job, string folder, string pattern)
        => context.CronlynConfiguration.Add(c => c.AddJob<ParseFileJob, IncomingFile>(job, j => j.RunOnFiles(folder, pattern, files => files.AfterSuccess = _afterSuccess)));

    private void Write(string name, int length)
    {
        var path = Path.Combine(_inbox, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[length]);
    }

    private static IncomingFile Payload(JobExecution job) => JsonSerializer.Deserialize<IncomingFile>(job.Payload!, JsonSerializerOptions.Web)!;

    private async Task<IReadOnlyList<JobExecution>> JobsAsync(string job)
    {
        await context.EnsureStartedAsync();
        return (await context.JobStorage.QueryJobsAsync(new JobQuery { JobName = job, Limit = 100 })).Items;
    }
}
