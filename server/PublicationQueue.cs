using System.Globalization;
using Npgsql;

namespace Locus.Server;

// Private durable queue. Admission is independent of worker execution.
// No HTTP process needs Docker or a staging mount.
internal static class PublicationQueue
{
    private const int AdmissionLock = 1279872086;
    private const int SchedulerLock = 1279872087;
    private const int MaxPending = 32;
    private const int MaxOwnerPending = 2;
    private const long MaxPendingBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxUploading = 2;
    private const int MaxHttpJobs = 128;
    private const int MaxOwnerHttpJobs = 8;
    private const long MaxHttpBytes = 16L * 1024 * 1024 * 1024;
    private const long MaxOwnerHttpBytes = 2L * 1024 * 1024 * 1024;

    internal sealed class RequestConflict : Exception { }
    internal sealed class CapacityExceeded : Exception { }
    internal sealed record Admission(Job Job, bool Created);

    internal sealed record Job(Guid Id, Guid OwnerId, Guid RequestId,
        string ArchiveSha256, long ArchiveBytes, string State, int Runs, Guid? PublicationId);

    private const string Columns = "id,owner_id,request_id,archive_sha256,archive_bytes,state,runs,publication_id";

    private static Job Read(NpgsqlDataReader row) => new(row.GetGuid(0), row.GetGuid(1),
        row.GetGuid(2), row.GetString(3), row.GetInt64(4), row.GetString(5), row.GetInt32(6),
        row.IsDBNull(7) ? null : row.GetGuid(7));

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? tx,
        string sql, params (string Name, object Value)[] values)
    {
        var command = new NpgsqlCommand(sql, connection, tx);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static async Task<Job?> OneAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var row = await command.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) ? Read(row) : null;
    }

    // Caller must already have committed and verified the raw input blob.
    // Only a trusted owner and content reference enter this boundary.
    internal static async Task<Job> EnqueueAsync(NpgsqlDataSource db, Guid owner, Guid request,
        BlobReference blob, CancellationToken ct) =>
        (await AdmitAsync(db, owner, request, blob, false, ct)).Job;

    internal static Task<Admission> ReserveUploadAsync(NpgsqlDataSource db, Guid owner, Guid request,
        BlobReference expected, CancellationToken ct) => AdmitAsync(db, owner, request, expected, true, ct);

    private static async Task<Admission> AdmitAsync(NpgsqlDataSource db, Guid owner, Guid request,
        BlobReference blob, bool uploading, CancellationToken ct)
    {
        if (owner == Guid.Empty || request == Guid.Empty ||
            blob != BlobReference.FromDigest(new(blob.Bytes, blob.Sha256)))
            throw new ArgumentException("Invalid publication request.");
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // Serialize admission, including quotas for concurrent accounts.
        await using (var gate = Command(connection, tx, "SELECT pg_advisory_xact_lock(@key)", ("key", AdmissionLock)))
            await gate.ExecuteNonQueryAsync(ct);
        await using (var active = Command(connection, tx,
            "SELECT id FROM players WHERE id=@owner AND active FOR SHARE", ("owner", owner)))
            if (await active.ExecuteScalarAsync(ct) is not Guid)
                throw new UnauthorizedAccessException("Inactive publication owner.");

        Job? existing;
        await using (var previous = Command(connection, tx,
            "SELECT " + Columns + " FROM publication_jobs WHERE owner_id=@owner AND request_id=@request",
            ("owner", owner), ("request", request)))
            existing = await OneAsync(previous, ct);
        if (existing is not null)
        {
            if (existing.ArchiveSha256 != blob.Sha256 || existing.ArchiveBytes != blob.Bytes)
                throw new RequestConflict();
            await tx.CommitAsync(ct);
            return new(existing, false);
        }

        await using (var quota = Command(connection, tx, """
            SELECT count(*), count(*) FILTER (WHERE owner_id=@owner),
                   COALESCE(sum(archive_bytes),0)::bigint,
                   count(*) FILTER (WHERE state='uploading'),
                   count(*) FILTER (WHERE state='uploading' AND owner_id=@owner)
            FROM publication_jobs WHERE state IN ('uploading','queued','running')
            """, ("owner", owner)))
        await using (var row = await quota.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct) || row.GetInt64(0) >= MaxPending ||
                row.GetInt64(1) >= MaxOwnerPending || row.GetInt64(2) > MaxPendingBytes - blob.Bytes ||
                (uploading && (row.GetInt64(3) >= MaxUploading || row.GetInt64(4) != 0)))
                throw new CapacityExceeded();
        }
        // Terminal HTTP jobs still reserve their logical storage budget.
        // Until reference-aware GC exists, repeated submissions cannot
        // grow raw stored objects or database rows without a finite bound.
        if (uploading)
        {
            await using var retained = Command(connection, tx, """
                SELECT count(*), count(*) FILTER (WHERE owner_id=@owner),
                       COALESCE(sum(archive_bytes),0)::bigint,
                       COALESCE(sum(archive_bytes) FILTER (WHERE owner_id=@owner),0)::bigint
                FROM publication_jobs WHERE http_ingress
                """, ("owner", owner));
            await using var row = await retained.ExecuteReaderAsync(ct);
            if (!await row.ReadAsync(ct) || row.GetInt64(0) >= MaxHttpJobs ||
                row.GetInt64(1) >= MaxOwnerHttpJobs || row.GetInt64(2) > MaxHttpBytes - blob.Bytes ||
                row.GetInt64(3) > MaxOwnerHttpBytes - blob.Bytes)
                throw new CapacityExceeded();
        }
        Job job;
        await using (var insert = Command(connection, tx, """
            INSERT INTO publication_jobs(id,owner_id,request_id,archive_sha256,archive_bytes,state,http_ingress)
            VALUES (@id,@owner,@request,@hash,@bytes,@state,@http) RETURNING
            """ + " " + Columns, ("id", Guid.NewGuid()), ("owner", owner), ("request", request),
            ("hash", blob.Sha256), ("bytes", blob.Bytes),
            ("state", uploading ? "uploading" : "queued"), ("http", uploading)))
            job = await OneAsync(insert, ct) ?? throw new InvalidOperationException("Missing admitted job.");
        await tx.CommitAsync(ct);
        return new(job, true);
    }

    internal static async Task<Job?> FindAsync(NpgsqlDataSource db, Guid owner, Guid request, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var command = Command(connection, null,
            "SELECT " + Columns + " FROM publication_jobs WHERE owner_id=@owner AND request_id=@request",
            ("owner", owner), ("request", request));
        return await OneAsync(command, ct);
    }

    // Only the request which created the reservation may complete it.
    // No lease stealing or automatic expiry can race an active writer.
    internal static async Task<Job> CompleteUploadAsync(NpgsqlDataSource db, Guid id, bool committed,
        CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var command = Command(connection, null, """
            UPDATE publication_jobs SET state=CASE WHEN @committed THEN 'queued' ELSE 'failed' END,
                finished_at=CASE WHEN @committed THEN NULL ELSE now() END
            WHERE id=@id AND state='uploading' AND http_ingress RETURNING
            """ + " " + Columns, ("id", id), ("committed", committed));
        return await OneAsync(command, ct) ?? throw new InvalidOperationException("Upload reservation not available.");
    }

    // Non-pooled session lock coordinates run/recover commands. The durable
    // running slot additionally survives process or database disconnect.
    private static async Task<NpgsqlConnection> OpenSchedulerAsync(CancellationToken ct)
    {
        var settings = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("ConnectionStrings__Locus") ?? throw new InvalidOperationException("Database required."))
        { Pooling = false };
        var connection = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            await using var gate = Command(connection, null, "SELECT pg_try_advisory_lock(@key)", ("key", SchedulerLock));
            if (await gate.ExecuteScalarAsync(ct) is not true)
                throw new InvalidOperationException("Another scheduler is active.");
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    private static async Task<Job?> ClaimAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var blocked = Command(connection, tx,
            "SELECT EXISTS(SELECT 1 FROM publication_jobs WHERE state='running')"))
            if (await blocked.ExecuteScalarAsync(ct) is true)
                throw new InvalidOperationException("Interrupted job requires operator reconciliation.");
        Job? job;
        await using (var claim = Command(connection, tx, """
            UPDATE publication_jobs SET state='running', runs=runs+1
            WHERE id=(SELECT id FROM publication_jobs WHERE state='queued' ORDER BY sequence LIMIT 1 FOR UPDATE)
            RETURNING
            """ + " " + Columns))
            job = await OneAsync(claim, ct);
        await tx.CommitAsync(ct);
        return job;
    }

    private static async Task<Job> FinishAsync(NpgsqlConnection connection, Guid id,
        Guid? publication, CancellationToken ct)
    {
        await using var command = Command(connection, null, """
            UPDATE publication_jobs SET state=@state,publication_id=@publication,finished_at=now()
            WHERE id=@id AND state='running' RETURNING
            """ + " " + Columns, ("id", id), ("state", publication.HasValue ? "succeeded" : "rejected"));
        command.Parameters.Add("publication", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)publication ?? DBNull.Value;
        return await OneAsync(command, ct) ?? throw new InvalidOperationException("Missing running job.");
    }

    private static void RequireEmpty(string path)
    {
        if (Directory.EnumerateFileSystemEntries(path).Any())
            throw new InvalidOperationException("Scheduler work directory is not empty.");
    }

    private static void CleanStage(string stage)
    {
        // Never recurse through worker-controlled directories. Unexpected
        // entries require operator inspection; the running slot stays held.
        foreach (var entry in Directory.EnumerateFileSystemEntries(stage))
        {
            _ = LinuxPrivateFiles.RegularSize(entry, BlobReference.MaxBytes);
            File.Delete(entry);
        }
    }

    private static (FileBlobStore Store, string Stage, string Input) Workspace(string stagePath, string inputPath)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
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

        return (store, stage, input);
    }

    private static async Task<Job?> RunOneAsync(NpgsqlDataSource db, string stagePath,
        string inputPath, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var (store, stage, input) = Workspace(stagePath, inputPath);
        await using var scheduler = await OpenSchedulerAsync(ct);
        await WorkerContainer.RequireNoContainersAsync(ct);
        WorkerContainer.ValidateStage(stage);
        RequireEmpty(input);
        var job = await ClaimAsync(scheduler, ct);
        if (job is null) return null;
        // No cleanup on unexpected infrastructure errors: an orphan may
        // still hold the mount. Reconciliation is deliberately fail closed.
        await using (var active = db.CreateCommand("SELECT id FROM players WHERE id=@owner AND active"))
        {
            active.Parameters.AddWithValue("owner", job.OwnerId);
            if (await active.ExecuteScalarAsync(ct) is not Guid)
                return await FinishAsync(scheduler, job.Id, null, ct);
        }
        var archive = Path.Combine(input, "input.locuspack");
        await using (var source = await store.OpenVerifiedAsync(new(job.ArchiveBytes, job.ArchiveSha256), ct))
        await using (var destination = new FileStream(archive, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            UnixCreateMode = LinuxPrivateFiles.PendingMode
        }))
            await source.CopyToAsync(destination, 65536, ct);

        var package = await PackageStorage.StoreAsync(archive, stage, ct);
        Guid? publication = null;
        if (package is not null)
        {
            try { publication = (await MapPublication.PublishAsync(db, job.OwnerId, package, ct)).PublicationId; }
            catch (UnauthorizedAccessException) { /* account disabled while preparing */ }
        }
        // The isolated calls returned, including confirmed container cleanup.
        CleanStage(stage);
        File.Delete(archive);
        return await FinishAsync(scheduler, job.Id, publication, ct);
    }

    private static async Task<Job> RecoverAsync(Guid id, string stagePath, string inputPath, CancellationToken ct)
    {
        // Operator must have stopped the scheduler, reconciled all containers
        // and cleared both dedicated work directories before invoking this.
        var (_, stage, input) = Workspace(stagePath, inputPath);
        await using var scheduler = await OpenSchedulerAsync(ct);
        await WorkerContainer.RequireNoContainersAsync(ct);
        WorkerContainer.ValidateStage(stage);
        RequireEmpty(input);
        await using var command = Command(scheduler, null, """
            UPDATE publication_jobs SET
                state=CASE WHEN runs<3 THEN 'queued' ELSE 'failed' END,
                finished_at=CASE WHEN runs<3 THEN NULL ELSE now() END
            WHERE id=@id AND state='running' RETURNING
            """ + " " + Columns, ("id", id));
        return await OneAsync(command, ct) ?? throw new InvalidOperationException("No matching interrupted job.");
    }

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(8));
        var token = budget.Token;
        await using var db = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        if (!await Database.ReadyAsync(db, token))
            throw new InvalidOperationException("Database schema not ready.");
        switch (args)
        {
            case ["enqueue", var player, var request, var hash, var bytes]:
                var digest = new WorkerContract.Digest(long.Parse(bytes, NumberStyles.None, CultureInfo.InvariantCulture), hash);
                var blob = BlobReference.FromDigest(digest);
                var store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
                await using (var verified = await store.OpenVerifiedAsync(digest, token)) { }
                WorkerProcess.Write(await EnqueueAsync(db, Guid.ParseExact(player, "D"), Guid.ParseExact(request, "D"), blob, token));
                return 0;
            case ["abort-upload", var uploadId, "--api-stopped"]:
                // Offline operator reconciliation only. All API writers
                // must be stopped before releasing an interrupted slot.
                WorkerProcess.Write(await CompleteUploadAsync(db, Guid.ParseExact(uploadId, "D"), false, token));
                return 0;
            case ["run-one", var stage, var input]:
                var job = await RunOneAsync(db, stage, input, token);
                if (job is null) WorkerProcess.Write(new { state = "idle" });
                else WorkerProcess.Write(job);
                return 0;
            case ["recover", var id, var recoveryStage, var recoveryInput, "--reconciled"]:
                WorkerProcess.Write(await RecoverAsync(Guid.ParseExact(id, "D"), recoveryStage, recoveryInput, token));
                return 0;
            default:
                throw new ArgumentException("Invalid publication queue command.");
        }
    }
}
