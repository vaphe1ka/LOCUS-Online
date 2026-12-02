using Npgsql;

namespace Locus.Server;

// Shared single-host execution gate for publication and replay jobs.
// The non-pooled lock spans the job; persistent running states survive
// loss of the connection. No automatic lease stealing.
internal static class WorkerScheduler
{
    private const int SchedulerLock = 1279872087;

    internal static Task<NpgsqlConnection> OpenAsync(CancellationToken ct)=>OpenAsync(ct,true);
    private static async Task<NpgsqlConnection> OpenAsync(CancellationToken ct,bool requireBinding)
    {
        var settings = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("ConnectionStrings__Locus") ?? throw new InvalidOperationException("Database required."))
        { Pooling = false };
        var connection = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            string? mode;
            await using(var gate=new NpgsqlCommand("""
                SELECT pg_try_advisory_lock(@key),mode FROM worker_daemon_binding WHERE singleton
                """,connection))
            {
                gate.Parameters.AddWithValue("key",SchedulerLock);
                await using var row=await gate.ExecuteReaderAsync(ct);
                if(!await row.ReadAsync(ct)||!row.GetBoolean(0))
                    throw new InvalidOperationException("Missing daemon binding or another scheduler is active.");
                mode=row.IsDBNull(1)?null:row.GetString(1);
            }
            if(requireBinding)
            {
                var selected=WorkerContainer.DaemonMode();
                if(mode is not null&&mode!=selected)
                    throw new InvalidOperationException("Worker daemon profile changed; offline reconciliation and explicit rebind required.");
                if(mode is null)
                {
                    // Do not permanently select a daemon that is unavailable,
                    // misconfigured or still has an unreconciled worker.
                    // Hold the DB gate throughout validation and binding.
                    await WorkerContainer.RequireNoContainersAsync(ct);
                    await using var bind=new NpgsqlCommand("""
                        UPDATE worker_daemon_binding SET mode=@mode WHERE singleton AND mode IS NULL
                        """,connection);
                    bind.Parameters.AddWithValue("mode",selected);
                    if(await bind.ExecuteNonQueryAsync(ct)!=1)
                        throw new InvalidOperationException("Worker daemon binding changed.");
                }
            }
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

    internal sealed record Recovery(int Publications, int Replays)
    {
        internal int Count => Publications + Replays;
    }

    // Only the supervisor uses automatic recovery. The exact workspace is
    // locked before the DB gate; no timeout or expired heartbeat steals it.
    // Unknown files or orphan containers require operator intervention.
    // Trusted operator attestation: the previous daemon has been stopped
    // and all its labeled containers reconciled on the old host. The new
    // daemon and workspace must also be clean; never rebind a running job.
    internal static async Task<int> RebindDaemonAsync(string stage,string input,string previous,CancellationToken ct)
    {
        var selected=WorkerContainer.DaemonMode();
        if(previous is not ("rootful" or "rootless")||previous==selected)
            throw new ArgumentException("Expected a different previous daemon profile.");
        using var workspace=Workspace.Open(stage,input);
        await using var scheduler=await OpenAsync(ct,false);
        await using var tx=await scheduler.BeginTransactionAsync(ct);
        await RequireNoRunningAsync(scheduler,tx,ct);
        await workspace.RequireCleanAsync(ct);
        await using var bind=new NpgsqlCommand("""
            UPDATE worker_daemon_binding SET mode=@mode WHERE singleton AND mode=@previous
            """,scheduler,tx);
        bind.Parameters.AddWithValue("mode",selected);
        bind.Parameters.AddWithValue("previous",previous);
        if(await bind.ExecuteNonQueryAsync(ct)!=1)
            throw new InvalidOperationException("Previous daemon profile mismatch.");
        await tx.CommitAsync(ct);
        WorkerProcess.Write(new{previous,mode=selected});
        return 0;
    }

    internal static async Task<Recovery> ReconcileAsync(string stage, string input, CancellationToken ct)
    {
        using var workspace = Workspace.Open(stage, input);
        await using var scheduler = await OpenAsync(ct);
        await workspace.ReconcileScratchAsync(ct);
        await using var tx = await scheduler.BeginTransactionAsync(ct);
        await using var publication = new NpgsqlCommand("""
            UPDATE publication_jobs j SET
                state=CASE WHEN NOT EXISTS(SELECT 1 FROM players p WHERE p.id=j.owner_id AND p.active
                    AND p.account_epoch=j.account_epoch) THEN 'rejected'
                    WHEN runs<3 THEN 'queued' ELSE 'failed' END,
                finished_at=CASE WHEN runs<3 AND EXISTS(SELECT 1 FROM players p WHERE p.id=j.owner_id AND p.active
                    AND p.account_epoch=j.account_epoch) THEN NULL ELSE now() END
            WHERE state='running'
            """, scheduler, tx);
        var publications = await publication.ExecuteNonQueryAsync(ct);
        await using var replay = new NpgsqlCommand("""
            UPDATE attempts a SET state=CASE WHEN NOT EXISTS(SELECT 1 FROM players p
                WHERE p.id=a.player_id AND p.active AND p.account_epoch=a.account_epoch) THEN 'rejected'
                WHEN verification_runs<3 THEN 'queued' ELSE 'failed' END
            WHERE state='running'
            """, scheduler, tx);
        var replays = await replay.ExecuteNonQueryAsync(ct);
        if (publications + replays > 1)
            throw new InvalidOperationException("Multiple interrupted claims; manual investigation required.");
        await tx.CommitAsync(ct);
        return new(publications, replays);
    }

    internal sealed record Workspace(FileBlobStore Store, string Stage, string Input,
        Microsoft.Win32.SafeHandles.SafeFileHandle LocalLock,
        Microsoft.Win32.SafeHandles.SafeFileHandle StageLock) : IDisposable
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
            var localLock = LinuxPrivateFiles.LockDirectory(input);
            try { return new(store, stage, input, localLock, LinuxPrivateFiles.LockDirectory(stage)); }
            catch { localLock.Dispose(); throw; }
        }

        public void Dispose() { StageLock.Dispose(); LocalLock.Dispose(); }

        // Invoke while holding the scheduler lock.
        internal async Task RequireCleanAsync(CancellationToken ct)
        {
            await WorkerContainer.RequireNoContainersAsync(ct);
            WorkerContainer.ValidateStage(Stage);
            if (Directory.EnumerateFileSystemEntries(Input).Any())
                throw new InvalidOperationException("Scheduler input directory is not empty.");
        }

        internal async Task ReconcileScratchAsync(CancellationToken ct)
        {
            await WorkerContainer.RequireNoContainersAsync(ct);
            WorkerContainer.ValidateStage(Stage, requireEmpty: false);
            var stageFiles = Directory.EnumerateFileSystemEntries(Stage).Take(1025).ToArray();
            if (stageFiles.Length > 1024) throw new IOException("Too many scratch entries.");
            var inputFiles = Directory.EnumerateFileSystemEntries(Input).Take(3).ToArray();
            if (inputFiles.Length > 1) throw new IOException("Unexpected scheduler inputs.");
            // Validate the entire snapshot before deleting anything. Never
            // recursively delete, traverse links or touch the object store.
            foreach (var file in stageFiles)
                LinuxPrivateFiles.RequireScratchFile(file, BlobReference.MaxBytes);
            foreach (var file in inputFiles)
            {
                if (Path.GetFileName(file) is not ("input.locuspack" or "input.replay"))
                    throw new IOException("Unexpected scheduler input name.");
                LinuxPrivateFiles.RequireScratchFile(file, BlobReference.MaxBytes);
            }
            ct.ThrowIfCancellationRequested();
            foreach (var file in stageFiles.Concat(inputFiles)) File.Delete(file);
            await RequireCleanAsync(ct);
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
