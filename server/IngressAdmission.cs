using Npgsql;

namespace Locus.Server;

// One short PostgreSQL admission transaction for both binary ingress
// types. Reservations are durable; this gate is never held during I/O.
internal static class IngressAdmission
{
    private const int AdmissionLock = 1279872086;
    private const int MaxUploading = 2;

    internal static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid owner, CancellationToken ct)
    {
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, tx))
        {
            gate.Parameters.AddWithValue("key", AdmissionLock);
            await gate.ExecuteNonQueryAsync(ct);
        }
        await using var active = new NpgsqlCommand(
            "SELECT id FROM players WHERE id=@owner AND active FOR SHARE", connection, tx);
        active.Parameters.AddWithValue("owner", owner);
        if (await active.ExecuteScalarAsync(ct) is not Guid) throw new UnauthorizedAccessException();
    }

    internal sealed record Recovery(bool Busy, int Publications, int Replays);

    // A disconnected request may have committed the object but not its SQL
    // receipt. Do NOT infer proof of upload from an existing deduplicated
    // digest: preserve the declared identity and require a body retry.
    internal static async Task<Recovery> ReconcileAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        var store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
        using var lease = store.TryLockIngress(exclusive: true);
        if (lease is null) return new(true, 0, 0);
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, tx))
        {
            gate.Parameters.AddWithValue("key", AdmissionLock);
            await gate.ExecuteNonQueryAsync(ct);
        }
        // Match account moderation/finalization's order: player before job.
        await using (var players = new NpgsqlCommand("""
            SELECT p.id FROM players p WHERE p.id IN (
                SELECT owner_id FROM publication_jobs WHERE state='uploading'
                UNION SELECT player_id FROM attempts WHERE state='uploading')
            ORDER BY p.id FOR SHARE
            """, connection, tx))
        await using (var rows = await players.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct)) { }
        await using var publications = new NpgsqlCommand("""
            UPDATE publication_jobs j SET
                state=CASE WHEN NOT p.active OR p.account_epoch<>j.account_epoch THEN 'rejected'
                    WHEN j.upload_runs<3 THEN 'retryable' ELSE 'failed' END,
                finished_at=CASE WHEN p.active AND p.account_epoch=j.account_epoch AND j.upload_runs<3
                    THEN NULL ELSE now() END
            FROM players p WHERE j.owner_id=p.id AND j.state='uploading' AND j.http_ingress
            """, connection, tx);
        var maps = await publications.ExecuteNonQueryAsync(ct);
        await using var replays = new NpgsqlCommand("""
            UPDATE attempts a SET state=CASE WHEN p.active AND p.account_epoch=a.account_epoch
                AND a.expires_at>now() AND a.upload_runs<3 THEN 'retryable' ELSE 'failed' END
            FROM players p WHERE a.player_id=p.id AND a.state='uploading'
            """, connection, tx);
        var scores = await replays.ExecuteNonQueryAsync(ct);
        if (maps + scores > MaxUploading)
            throw new InvalidOperationException("Unexpected upload reservation count.");
        await tx.CommitAsync(ct);
        return new(false, maps, scores);
    }

    // Call under LockAsync, before inserting any new uploading state.
    internal static async Task<bool> HasUploadSlotAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid owner, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*), count(*) FILTER (WHERE owner_id=@owner)
            FROM (
                SELECT owner_id FROM publication_jobs WHERE state='uploading'
                UNION ALL
                SELECT player_id AS owner_id FROM attempts WHERE state='uploading'
            ) uploading
            """, connection, tx);
        command.Parameters.AddWithValue("owner", owner);
        await using var row = await command.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) && row.GetInt64(0) < MaxUploading && row.GetInt64(1) == 0;
    }
}
