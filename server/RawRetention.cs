using Npgsql;

namespace Locus.Server;

// Private policy: expire abandoned retries, then release unsuccessful raw
// references after seven terminal days. Keep receipts and digest identities.
internal static class RawRetention
{
    private const int BatchSize = 256;
    internal sealed record Batch(long Count, long LogicalBytes);
    internal sealed record Result(bool Busy, bool Apply, Batch ExpirePublications, Batch ExpireReplays,
        Batch ReleasePublications, Batch ReleaseReplays);

    // Every statement selects at most BatchSize, in stable oldest-first
    // order. Apply uses row locks and returns only actually changed rows.
    private static async Task<Batch> ProcessAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        bool apply, string table, string bytes, string order, string predicate, string update,
        CancellationToken ct)
    {
        // All fragments are fixed internal literals, never user input.
        var candidates = $"SELECT id,{bytes} AS bytes FROM {table} WHERE {predicate} ORDER BY {order},id LIMIT @limit";
        var sql = apply
            ? $"WITH selected AS ({candidates} FOR UPDATE SKIP LOCKED), changed AS " +
                $"(UPDATE {table} t SET {update} FROM selected s WHERE t.id=s.id RETURNING s.bytes) " +
                "SELECT count(*),COALESCE(sum(bytes),0)::bigint FROM changed"
            : $"SELECT count(*),COALESCE(sum(bytes),0)::bigint FROM ({candidates}) selected";
        await using var command = new NpgsqlCommand(sql,connection,tx);
        command.Parameters.AddWithValue("limit",BatchSize);
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) throw new InvalidOperationException("Missing retention count.");
        return new(row.GetInt64(0),row.GetInt64(1));
    }

    internal static async Task<Result> RunAsync(FileBlobStore store,NpgsqlDataSource db,bool apply,CancellationToken ct)
    {
        using var root = store.TryLockIngress(exclusive:true);
        if (root is null) return new(true,apply,new(0,0),new(0,0),new(0,0),new(0,0));
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // Same order as HTTP admission: root lease then SQL admission gate.
        await IngressAdmission.LockGateAsync(connection,tx,ct);
        var mapsExpired = await ProcessAsync(connection,tx,apply,"publication_jobs","archive_bytes","created_at",
            "state='retryable' AND created_at<=now()-interval '72 hours'",
            "state='failed',finished_at=now()",ct);
        var replaysExpired = await ProcessAsync(connection,tx,apply,"attempts","replay_bytes","expires_at",
            "state='retryable' AND expires_at<=now()","state='failed'",ct);
        var mapsReleased = await ProcessAsync(connection,tx,apply,"publication_jobs","archive_bytes","finished_at",
            "state IN ('failed','rejected') AND raw_released_at IS NULL AND finished_at<=now()-interval '7 days'",
            "raw_released_at=now()",ct);
        var replaysReleased = await ProcessAsync(connection,tx,apply,"attempts","replay_bytes","terminal_failure_at",
            "state IN ('failed','rejected') AND replay_sha256 IS NOT NULL AND raw_released_at IS NULL " +
            "AND terminal_failure_at<=now()-interval '7 days' " +
            "AND NOT EXISTS(SELECT 1 FROM verified_scores v WHERE v.attempt_id=attempts.id)",
            "raw_released_at=now()",ct);
        await tx.CommitAsync(ct);
        return new(false,apply,mapsExpired,replaysExpired,mapsReleased,replaysReleased);
    }
}
