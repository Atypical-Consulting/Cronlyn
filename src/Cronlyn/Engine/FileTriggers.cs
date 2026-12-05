using System.Text.Json;
using System.Text.Json.Serialization;
using Cronlyn.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cronlyn.Engine;

/// <summary>
/// The scans of the jobs that run on files (<c>job.RunOnFiles</c>), a poll of <see cref="PollTriggers"/>: a file unchanged on two scans in a row
/// is renamed into <c>&lt;folder&gt;/.cronlyn/work/&lt;id&gt;-&lt;name&gt;</c> and becomes an item keyed by the claim's id; after its job succeeds,
/// <see cref="FileTriggerMiddleware"/> moves or deletes it.
/// </summary>
internal static class FileTriggers
{
    /// <summary>The tag of a job that runs on a file: the claim's id, the start of the file's name in the work folder.</summary>
    internal const string ClaimTag = "cronlyn.file";

    /// <summary>Registers the middleware that moves or deletes each file after its job succeeds, last, so it runs right around the job.</summary>
    internal static void Register(CronlynBuilder builder)
    {
        if (builder.Jobs.Any(j => j.Options.Files is not null))
        {
            builder.Services.AddScoped<IJobMiddleware, FileTriggerMiddleware>();
        }
    }

    /// <summary>Fails the node's start when the folder of a job that runs on files does not exist.</summary>
    internal static void CheckFolders(JobRegistry registry)
    {
        foreach (var job in registry.All)
        {
            if (job.Options.Files is { } files && !Directory.Exists(files.Folder))
            {
                throw new CronlynException(
                    CronlynErrorCodes.InvalidRequest,
                    $"The folder '{files.Folder}' of the job '{job.Name}' does not exist.",
                    "Create the folder, or mount the share, before the node starts.");
            }
        }
    }

    /// <summary>The folder files are claimed into.</summary>
    internal static string WorkFolder(string folder) => Path.GetFullPath(Path.Combine(folder, ".cronlyn", "work"));

    /// <summary>
    /// Yields the claimed files that never had a job (a node stopped between the rename and the enqueue), then claims the files whose length
    /// and write time are those of the previous scan, kept in the cursor. Each claim whose job was enqueued or seen is remembered in the cursor,
    /// so its file never runs again once that job is deleted, by hand or by retention. Throws <see cref="CronlynErrorCodes.InvalidRequest"/> when the
    /// folder cannot be written to.
    /// </summary>
    internal static async Task<IEnumerable<PollItem<IncomingFile>>> ScanAsync(PollContext poll, FileTriggerOptions files, CancellationToken cancellationToken)
    {
        var work = WorkFolder(files.Folder);
        var items = new List<PollItem<IncomingFile>>();
        var previous = poll.Cursor is { } cursor ? JsonSerializer.Deserialize(cursor, FileTriggerJsonContext.Default.DictionaryStringString) : null;
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Directory.Exists(work))
        {
            var storage = poll.Services.GetRequiredService<IJobStorage>();
            foreach (var file in new DirectoryInfo(work).GetFiles())
            {
                if (ClaimId(file.Name) is not { } id)
                {
                    continue;
                }

                var had = "/" + id; // the claim had a job; never an inbox file's name, which has no '/'
                if (previous?.ContainsKey(had) == true
                    || (await storage.QueryJobsAsync(new JobQuery { Tags = new Dictionary<string, string>(StringComparer.Ordinal) { [ClaimTag] = id }, Limit = 1 }, cancellationToken)).Items.Count > 0)
                {
                    seen[had] = "";
                }
                else
                {
                    items.Add(Item(id, file.FullName, file.Name[(id.Length + 1)..], file.Length, file.LastWriteTimeUtc));
                }
            }
        }

        foreach (var file in new DirectoryInfo(files.Folder).EnumerateFiles(files.Pattern, SearchOption.TopDirectoryOnly))
        {
            if (file.Name is ['.', ..])
            {
                continue;
            }

            var (name, length, written) = (file.Name, file.Length, file.LastWriteTimeUtc);
            var sighting = $"{length}:{written.Ticks}";
            if (previous?.GetValueOrDefault(name) != sighting)
            {
                seen[name] = sighting; // new or still changing: taken at the next scan if it stays the same
                continue;
            }

            var id = Guid.NewGuid().ToString("N");
            var path = Path.Combine(work, $"{id}-{name}");
            try
            {
                Directory.CreateDirectory(work);
                file.MoveTo(path);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new CronlynException(
                    CronlynErrorCodes.InvalidRequest,
                    $"The folder '{files.Folder}' cannot be written to: each file is moved into '.cronlyn/work' before its job runs.",
                    "Give the application the permission to create folders, rename and delete files in the folder.",
                    exception);
            }
            catch (IOException)
            {
                continue; // another node took it, or it is locked: the next scans see it again
            }

            seen["/" + id] = ""; // saved with the cursor only once its job is enqueued
            items.Add(Item(id, path, name, length, written));
        }

        poll.Cursor = JsonSerializer.Serialize(seen, FileTriggerJsonContext.Default.DictionaryStringString);
        return items;
    }

    /// <summary>The claim's id at the start of a work file's name (<c>&lt;32 hex digits&gt;-&lt;name&gt;</c>), or null for any other file.</summary>
    internal static string? ClaimId(string workName)
        => workName.Length > 33 && workName[32] == '-' && Guid.TryParseExact(workName[..32], "N", out _) ? workName[..32] : null;

    private static PollItem<IncomingFile> Item(string id, string path, string name, long length, DateTime written)
        => new(id, new IncomingFile(path, name, length, new DateTimeOffset(written, TimeSpan.Zero)));
}

/// <summary>Moves or deletes the file of a job that runs on files once the job succeeds; a failure leaves the file in the work folder.</summary>
internal sealed partial class FileTriggerMiddleware(JobRegistry registry, ILogger<FileTriggerMiddleware> logger) : IJobMiddleware
{
    public async Task InvokeAsync(JobContext context, JobDelegate next)
    {
        await next(context);
        if (registry.Find(context.JobName)?.Options.Files is not { } files || !context.Tags.TryGetValue(FileTriggers.ClaimTag, out var id))
        {
            return;
        }

        var path = "";
        try
        {
            path = Directory.GetFiles(FileTriggers.WorkFolder(files.Folder), $"{id}-*").Single();
            if (files.AfterSuccess == AfterFile.Delete)
            {
                File.Delete(path);
                return;
            }

            var name = Path.GetFileName(path)[(id.Length + 1)..];
            var done = Path.Combine(files.DoneFolder, name);
            if (File.Exists(done))
            {
                done = Path.Combine(files.DoneFolder, $"{Path.GetFileNameWithoutExtension(name)}-{id}{Path.GetExtension(name)}");
            }

            Directory.CreateDirectory(files.DoneFolder);
            File.Move(path, done); // copies then deletes when the done folder is on another volume
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.FileNotMoved(logger, exception, path, context.JobId);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "The file '{Path}' of job {JobId} stays in the work folder: it could not be moved or deleted after the job succeeded.")]
        public static partial void FileNotMoved(ILogger logger, Exception exception, string path, JobId jobId);
    }
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class FileTriggerJsonContext : JsonSerializerContext;
