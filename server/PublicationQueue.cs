using System.Globalization;
using Npgsql;

namespace Locus.Server;

// Private durable queue. Admission is independent of worker execution.
// No HTTP process needs Docker or a staging mount.
internal static class PublicationQueue
{
    private const int MaxPending = 32;
    private const int MaxOwnerPending = 2;
    private const long MaxPendingBytes = 2L * 1024 * 1024 * 1024;
    private const int MaxDailyHttpJobs = 128;
    private const int MaxOwnerDailyHttpJobs = 8;
    private const int MaxRetainedHttpJobs = 128;
    private const int MaxOwnerRetainedHttpJobs = 8;
    private const long MaxHttpBytes = 16L * 1024 * 1024 * 1024;
    private const long MaxOwnerHttpBytes = 2L * 1024 * 1024 * 1024;

    internal sealed class RequestConflict : Exception { }
    internal sealed class CapacityExceeded : Exception { }
    internal sealed record Admission(Job Job, bool Created);
    // Null Target is reserved for the trusted operator path. A non-null
    // Target with null IDs explicitly means create, not blind update.
    internal const int RightsVersion = 1;
    internal sealed record Target(Guid? SetId, Guid? BasePublicationId);

    internal sealed record Job(Guid Id, Guid OwnerId, Guid RequestId,
        string ArchiveSha256, long ArchiveBytes, string State, int Runs, Guid? PublicationId, int UploadRuns,
        bool HasPrecondition, Guid? ExpectedSetId, Guid? ExpectedBasePublicationId, string? FailureCode, long? ExpectedVisibilityVersion,int RightsVersion);

    private const string Columns = "id,owner_id,request_id,archive_sha256,archive_bytes,state,runs,publication_id,upload_runs," +
        "has_precondition,expected_set_id,expected_base_publication_id,failure_code,expected_visibility_version,rights_version";

    private static Job Read(NpgsqlDataReader row) => new(row.GetGuid(0), row.GetGuid(1),
        row.GetGuid(2), row.GetString(3), row.GetInt64(4), row.GetString(5), row.GetInt32(6),
        row.IsDBNull(7) ? null : row.GetGuid(7), row.GetInt32(8), row.GetBoolean(9),
        row.IsDBNull(10) ? null : row.GetGuid(10), row.IsDBNull(11) ? null : row.GetGuid(11),
        row.IsDBNull(12) ? null : row.GetString(12),row.IsDBNull(13)?null:row.GetInt64(13),row.GetInt32(14));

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
        (await AdmitAsync(db, owner, request, blob, false, null, ct)).Job;

    internal static Task<Admission> ReserveUploadAsync(NpgsqlDataSource db, Guid owner, Guid request,
        BlobReference expected, Target target, CancellationToken ct) => AdmitAsync(db, owner, request, expected, true, target, ct);

    private static async Task<Admission> AdmitAsync(NpgsqlDataSource db, Guid owner, Guid request,
        BlobReference blob, bool uploading, Target? target, CancellationToken ct)
    {
        if (owner == Guid.Empty || request == Guid.Empty ||
            blob != BlobReference.FromDigest(new(blob.Bytes, blob.Sha256)) ||
            uploading != (target is not null) ||
            (target is not null && (target.SetId.HasValue != target.BasePublicationId.HasValue ||
                target.SetId == Guid.Empty || target.BasePublicationId == Guid.Empty)))
            throw new ArgumentException("Invalid publication request.");
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // Serialize admission, including quotas for concurrent accounts.
        await IngressAdmission.LockAsync(connection, tx, owner, ct);

        Job? existing;
        await using (var previous = Command(connection, tx,
            "SELECT " + Columns + " FROM publication_jobs WHERE owner_id=@owner AND request_id=@request",
            ("owner", owner), ("request", request)))
            existing = await OneAsync(previous, ct);
        if (existing is not null)
        {
            if (existing.ArchiveSha256 != blob.Sha256 || existing.ArchiveBytes != blob.Bytes ||
                existing.HasPrecondition != (target is not null) ||
                existing.RightsVersion!=(uploading?RightsVersion:0) ||
                existing.ExpectedSetId != target?.SetId || existing.ExpectedBasePublicationId != target?.BasePublicationId)
                throw new RequestConflict();
            if (existing.State != "retryable" || !uploading)
            {
                await tx.CommitAsync(ct);
                return new(existing, false);
            }
            // The retained HTTP job already reserves its logical bytes.
            // Recheck active player, pending budgets and shared upload slot.
        }

        await using (var quota = Command(connection, tx, """
            SELECT count(*), count(*) FILTER (WHERE owner_id=@owner),
                   COALESCE(sum(archive_bytes),0)::bigint
            FROM publication_jobs WHERE state IN ('uploading','queued','running')
            """, ("owner", owner)))
        await using (var row = await quota.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct) || row.GetInt64(0) >= MaxPending ||
                row.GetInt64(1) >= MaxOwnerPending || row.GetInt64(2) > MaxPendingBytes - blob.Bytes)
                throw new CapacityExceeded();
        }
        // Successful publication bytes are retained by immutable package
        // references and physical storage admission, not an eternal upload
        // slot. Unresolved and unsuccessful raw requests remain bounded;
        // every new UUID also consumes a rolling daily admission budget.
        if (uploading)
        {
            if (!await IngressAdmission.HasUploadSlotAsync(connection, tx, owner, ct))
                throw new CapacityExceeded();
            if (existing is not null)
            {
                await using var retry = Command(connection, tx, """
                    UPDATE publication_jobs SET state='uploading',upload_runs=upload_runs+1
                    WHERE id=@id AND state='retryable' AND upload_runs<3
                        AND created_at>now()-interval '72 hours'
                        AND account_epoch=(SELECT account_epoch FROM players WHERE id=owner_id AND active)
                    RETURNING
                    """ + " " + Columns, ("id", existing.Id));
                var reserved = await OneAsync(retry, ct) ?? throw new RequestConflict();
                await tx.CommitAsync(ct);
                return new(reserved, true);
            }
            await using var retained = Command(connection, tx, """
                SELECT count(*), count(*) FILTER (WHERE owner_id=@owner),
                       COALESCE(sum(archive_bytes),0)::bigint,
                       COALESCE(sum(archive_bytes) FILTER (WHERE owner_id=@owner),0)::bigint
                FROM publication_jobs WHERE http_ingress AND state<>'succeeded' AND raw_released_at IS NULL
                """, ("owner", owner));
            await using (var row = await retained.ExecuteReaderAsync(ct))
            {
                if (!await row.ReadAsync(ct) || row.GetInt64(0) >= MaxRetainedHttpJobs ||
                    row.GetInt64(1) >= MaxOwnerRetainedHttpJobs || row.GetInt64(2) > MaxHttpBytes - blob.Bytes ||
                    row.GetInt64(3) > MaxOwnerHttpBytes - blob.Bytes)
                    throw new CapacityExceeded();
            }
            await using var recent = Command(connection,tx,"""
                SELECT count(*), count(*) FILTER (WHERE owner_id=@owner)
                FROM publication_jobs WHERE http_ingress AND created_at>now()-interval '24 hours'
                """, ("owner",owner));
            await using var recentRow = await recent.ExecuteReaderAsync(ct);
            if (!await recentRow.ReadAsync(ct) || recentRow.GetInt64(0)>=MaxDailyHttpJobs ||
                recentRow.GetInt64(1)>=MaxOwnerDailyHttpJobs)
                throw new CapacityExceeded();
        }
        Job job;
        await using (var insert = Command(connection, tx, """
            INSERT INTO publication_jobs(id,owner_id,request_id,archive_sha256,archive_bytes,state,http_ingress,upload_runs,
                has_precondition,expected_set_id,expected_base_publication_id,expected_visibility_version,rights_version)
            VALUES (@id,@owner,@request,@hash,@bytes,@state,@http,@uploadRuns,@checked,@set,@base,
                (SELECT visibility_version FROM song_sets WHERE id=@set AND owner_id=@owner AND visibility='published'),@rights) RETURNING
            """ + " " + Columns, ("id", Guid.NewGuid()), ("owner", owner), ("request", request),
            ("hash", blob.Sha256), ("bytes", blob.Bytes),
            ("state", uploading ? "uploading" : "queued"), ("http", uploading), ("uploadRuns", uploading ? 1 : 0),
            ("checked", target is not null),("rights",uploading?RightsVersion:0)))
        {
            insert.Parameters.Add("set", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)target?.SetId ?? DBNull.Value;
            insert.Parameters.Add("base", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)target?.BasePublicationId ?? DBNull.Value;
            job = await OneAsync(insert, ct) ?? throw new InvalidOperationException("Missing admitted job.");
        }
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
        await using var tx=await connection.BeginTransactionAsync(ct);
        long epoch;bool active;
        await using(var account=Command(connection,tx,"""
            SELECT p.account_epoch,p.active FROM players p
            WHERE p.id=(SELECT owner_id FROM publication_jobs WHERE id=@id) FOR SHARE OF p
            """,("id",id)))
        await using(var row=await account.ExecuteReaderAsync(ct))
        {
            if(!await row.ReadAsync(ct))throw new InvalidOperationException("Missing publication owner.");
            epoch=row.GetInt64(0);active=row.GetBoolean(1);
        }
        await using var command = Command(connection, tx, """
            UPDATE publication_jobs SET state=CASE WHEN NOT @active OR account_epoch<>@epoch THEN 'rejected'
                    WHEN @committed THEN 'queued' WHEN upload_runs<3 THEN 'retryable' ELSE 'failed' END,
                finished_at=CASE WHEN @active AND account_epoch=@epoch AND (@committed OR upload_runs<3)
                    THEN NULL ELSE now() END
            WHERE id=@id AND state='uploading' AND http_ingress RETURNING
            """ + " " + Columns, ("id", id), ("committed", committed),("active",active),("epoch",epoch));
        var result=await OneAsync(command,ct)??throw new InvalidOperationException("Upload reservation not available.");
        await tx.CommitAsync(ct);return result;
    }

    private sealed record Claim(Job Job,double? QueueWaitMs);

    private static async Task<Claim?> ClaimAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        await WorkerScheduler.RequireNoRunningAsync(connection, tx, ct);
        Claim? result;
        await using (var claim = Command(connection, tx, """
            UPDATE publication_jobs SET state='running', runs=runs+1
            WHERE id=(SELECT id FROM publication_jobs WHERE state='queued' ORDER BY sequence LIMIT 1 FOR UPDATE)
            RETURNING
            """ + " " + Columns + ", (extract(epoch FROM running_at-queued_at)*1000)::double precision"))
        await using (var row=await claim.ExecuteReaderAsync(ct))
            result=await row.ReadAsync(ct) ? new(Read(row),row.IsDBNull(15)?null:row.GetDouble(15)) : null;
        await tx.CommitAsync(ct);
        return result;
    }

    private static async Task<Job> RejectAsync(NpgsqlConnection connection, Guid id,
        string? failureCode, CancellationToken ct)
    {
        await using var command = Command(connection, null, """
            UPDATE publication_jobs SET state='rejected',failure_code=@failure,finished_at=now()
            WHERE id=@id AND state='running' RETURNING
            """ + " " + Columns, ("id", id));
        command.Parameters.Add("failure", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)failureCode ?? DBNull.Value;
        return await OneAsync(command, ct) ?? throw new InvalidOperationException("Missing running job.");
    }

    internal static async Task<Job?> RunOneAsync(NpgsqlDataSource db, string stagePath,
        string inputPath, CancellationToken ct)
    {
        using var workspace = WorkerScheduler.Workspace.Open(stagePath, inputPath);
        await using var scheduler = await WorkerScheduler.OpenAsync(ct);
        await workspace.RequireCleanAsync(ct);
        // A complete package may create several objects before the SQL
        // publication references are committed. Protect the entire interval.
        using var references = workspace.Store.TryLockIngress(exclusive: false) ??
            throw new IOException("Object store maintenance active.");
        var claim = await ClaimAsync(scheduler, ct);
        if (claim is null) return null;
        var job=claim.Job;
        using var telemetry=new JobTelemetry("publication",job.Id,claim.QueueWaitMs);
        var result=await ExecuteClaimAsync(db,workspace,scheduler,job,ct);
        return telemetry.Complete(result,result.State);
    }

    private static async Task<Job> ExecuteClaimAsync(NpgsqlDataSource db,WorkerScheduler.Workspace workspace,
        NpgsqlConnection scheduler,Job job,CancellationToken ct)
    {
        // No cleanup on unexpected infrastructure errors: an orphan may
        // still hold the mount. Reconciliation is deliberately fail closed.
        await using (var active = db.CreateCommand("SELECT p.id FROM players p WHERE p.id=@owner AND p.active AND EXISTS(SELECT 1 FROM publication_jobs j WHERE j.id=@job AND j.owner_id=p.id AND j.account_epoch=p.account_epoch)"))
        {
            active.Parameters.AddWithValue("owner", job.OwnerId);
            active.Parameters.AddWithValue("job", job.Id);
            if (await active.ExecuteScalarAsync(ct) is not Guid)
                return await RejectAsync(scheduler, job.Id, null, ct);
        }
        // A pre-upgrade HTTP reservation never gains blind-update rights.
        if (job.UploadRuns > 0 && !job.HasPrecondition)
            return await RejectAsync(scheduler, job.Id, "base_conflict", ct);
        var archive = Path.Combine(workspace.Input, "input.locuspack");
        await workspace.CopyVerifiedAsync(new(job.ArchiveBytes, job.ArchiveSha256), archive, ct);

        var package = await PackageStorage.StoreAsync(archive, workspace.Stage, ct);
        Guid? publication = null;
        string? failure = null;
        if (package is not null)
        {
            try { publication = (await MapPublication.PublishAsync(scheduler, job.OwnerId, package, ct, job)).PublicationId; }
            catch (MapPublication.BaseConflict) { failure = "base_conflict"; }
            catch (UnauthorizedAccessException) { /* account disabled while preparing */ }
        }
        // Success and its exact request receipt committed in the same DB
        // transaction. The scheduler still owns its exclusive workspace
        // through cleanup; a crash with leftovers fails closed on next open.
        workspace.CleanStage();
        File.Delete(archive);
        if (!publication.HasValue) return await RejectAsync(scheduler, job.Id, failure, ct);
        var completed = await FindAsync(db, job.OwnerId, job.RequestId, ct);
        return completed is { State: "succeeded" } && completed.PublicationId == publication
            ? completed : throw new InvalidOperationException("Missing committed publication receipt.");
    }

    private static async Task<Job> RecoverAsync(Guid id, string stagePath, string inputPath, CancellationToken ct)
    {
        // Operator must have stopped the scheduler, reconciled all containers
        // and cleared both dedicated work directories before invoking this.
        using var workspace = WorkerScheduler.Workspace.Open(stagePath, inputPath);
        await using var scheduler = await WorkerScheduler.OpenAsync(ct);
        await workspace.RequireCleanAsync(ct);
        await using var command = Command(scheduler, null, """
            UPDATE publication_jobs SET
                state=CASE WHEN account_epoch<>(SELECT account_epoch FROM players WHERE id=owner_id AND active)
                    OR NOT EXISTS(SELECT 1 FROM players WHERE id=owner_id AND active) THEN 'rejected'
                    WHEN runs<3 THEN 'queued' ELSE 'failed' END,
                finished_at=CASE WHEN runs<3 AND account_epoch=(SELECT account_epoch FROM players WHERE id=owner_id AND active)
                    THEN NULL ELSE now() END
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
            case ["enqueue-file", var filePlayer, var fileRequest, var path, var fileHash, var fileBytes]:
            {
                var digest = new WorkerContract.Digest(long.Parse(fileBytes, NumberStyles.None, CultureInfo.InvariantCulture), fileHash);
                var store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
                using var references = store.TryLockIngress(exclusive: false) ??
                    throw new IOException("Object store maintenance active.");
                var source = WorkerContainer.SafePath(path,false);
                store.RequireSeparate(source);
                var blob = await PackageStorage.PutFileAsync(store,source,digest,token);
                WorkerProcess.Write(await EnqueueAsync(db, Guid.ParseExact(filePlayer,"D"),
                    Guid.ParseExact(fileRequest,"D"),blob,token));
                return 0;
            }
            case ["enqueue", var player, var request, var hash, var bytes]:
            {
                var digest = new WorkerContract.Digest(long.Parse(bytes, NumberStyles.None, CultureInfo.InvariantCulture), hash);
                var blob = BlobReference.FromDigest(digest);
                var store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
                using var references = store.TryLockIngress(exclusive: false) ??
                    throw new IOException("Object store maintenance active.");
                await using (var verified = await store.OpenVerifiedAsync(digest, token)) { }
                WorkerProcess.Write(await EnqueueAsync(db, Guid.ParseExact(player, "D"), Guid.ParseExact(request, "D"), blob, token));
                return 0;
            }
            case ["abort-upload", var uploadId, "--api-stopped"]:
                // Retain the explicit operator command, but prove writer
                // exclusion rather than trusting the flag by itself.
                using (var ingress = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"))
                    .TryLockIngress(exclusive: true) ?? throw new IOException("Ingress active."))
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
