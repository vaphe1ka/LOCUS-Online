using Npgsql;

namespace Locus.Server;

// Shared single-host execution gate for publication and replay jobs.
// The non-pooled lock spans the job; persistent running states survive
// loss of the connection. No automatic lease stealing.
internal static class WorkerScheduler
{
    private const int SchedulerLock = 1279872087;

    internal static async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var settings = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("ConnectionStrings__Locus") ?? throw new InvalidOperationException("Database required."))
        { Pooling = false };
        var connection = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            await using var gate = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
            gate.Parameters.AddWithValue("key", SchedulerLock);
            if (await gate.ExecuteScalarAsync(ct) is not true)
                throw new InvalidOperationException("Another scheduler is active.");
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    internal static async Task RequireNoRunningAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM publication_jobs WHERE state='running')
                OR EXISTS(SELECT 1 FROM attempts WHERE state='running')
            """, connection, tx);
        if (await command.ExecuteScalarAsync(ct) is true)
            throw new InvalidOperationException("Interrupted job requires operator reconciliation.");
    }

    internal sealed record Workspace(FileBlobStore Store, string Stage, string Input,
        Microsoft.Win32.SafeHandles.SafeFileHandle LocalLock) : IDisposable
    {
        internal static Workspace Open(string stagePath, string inputPath)
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            if ((Environment.GetEnvironmentVariable("LOCUS_WORKER_MODE") ?? "container") != "container")
                throw new InvalidOperationException("Scheduler requires isolated workers.");
            var store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
            var stage = WorkerContainer.SafePath(stagePath, true);
            var input = WorkerContainer.SafePath(inputPath, true);
            LinuxPrivateFiles.RequirePrivateDirectory(stage);
            LinuxPrivateFiles.RequirePrivateDirectory(input);
            store.RequireSeparate(stage);
            store.RequireSeparate(input);
            if (stage == input || stage.StartsWith(input + "/", StringComparison.Ordinal) ||
                input.StartsWith(stage + "/", StringComparison.Ordinal))
                throw new InvalidOperationException("Scheduler input and stage must be separate.");
            return new(store, stage, input, LinuxPrivateFiles.LockDirectory(input));
        }

        public void Dispose() => LocalLock.Dispose();

        // Invoke while holding the scheduler lock.
        internal async Task RequireCleanAsync(CancellationToken ct)
        {
            await WorkerContainer.RequireNoContainersAsync(ct);
            WorkerContainer.ValidateStage(Stage);
            if (Directory.EnumerateFileSystemEntries(Input).Any())
                throw new InvalidOperationException("Scheduler input directory is not empty.");
        }

        internal void CleanStage()
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(Stage))
            {
                _ = LinuxPrivateFiles.RegularSize(entry, BlobReference.MaxBytes);
                File.Delete(entry);
            }
        }

        internal async Task CopyVerifiedAsync(WorkerContract.Digest digest, string destinationPath, CancellationToken ct)
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            await using var source = await Store.OpenVerifiedAsync(digest, ct);
            await using var destination = new FileStream(destinationPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                UnixCreateMode = LinuxPrivateFiles.PendingMode
            });
            await source.CopyToAsync(destination, 65536, ct);
        }
    }
}
