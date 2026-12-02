using System.Buffers.Binary;
using System.Security.Cryptography;
using Npgsql;

namespace Locus.Server;

// Owns server-issued attempt identity and replay admission. No gameplay
// calculations or worker execution in this component.
internal static class ServerAttempts
{
    internal const long MaxReplayBytes = 18_000_036; // LOCREP04 transport limit
    private const int MaxOwnerActive = 4;
    private const int MaxOwnerUnresolved = 32;
    private const int MaxUnresolved = 1024;
    private const int MaxOwnerDailyIssued = 128;
    private const int MaxDailyIssued = 4096;
    private const int MaxReplayPending = 32;
    private const int MaxOwnerReplayPending = 2;
    private const long MaxUnverifiedReplayBytes = 2L * 1024 * 1024 * 1024;
    private const long MaxOwnerUnverifiedReplayBytes = 128L * 1024 * 1024;

    internal sealed class Missing : Exception { }
    internal sealed class Conflict : Exception { }
    internal sealed class Capacity : Exception { }
    internal sealed record Attempt(Guid Id, Guid RequestId, Guid RevisionId,
        string GameplaySha256, long AudioDurationMs, int RatePercent, uint ModFlags, uint ModSeed,
        int JudgementVersion, int DifficultyVersion, int PerformanceVersion,
        DateTime IssuedAt, DateTime ExpiresAt, string State, string? ReplaySha256, long? ReplayBytes);
    internal sealed record Reservation(Attempt Attempt, bool Created);

    // The immutable revision holds trusted content metadata; the attempt
    // freezes the selected rule versions, rate, flags and server seed.
    private const string Select = """
        SELECT a.id,a.idempotency_key,a.revision_id,r.gameplay_sha256,r.audio_duration_ms,
               a.rate_percent,a.mod_flags,a.mod_seed,a.judgement_version,a.difficulty_version,
               a.performance_version,a.issued_at,a.expires_at,
               CASE WHEN a.state IN ('issued','retryable') AND a.expires_at<=now() THEN 'expired'
                    WHEN a.state IN ('issued','retryable') AND
                        (r.publication<>'published' OR s.visibility<>'published'
                            OR a.visibility_version<>s.visibility_version OR a.account_epoch<>account.account_epoch) THEN 'revoked'
                    ELSE a.state END,
               a.replay_sha256,a.replay_bytes
        FROM attempts a JOIN revisions r ON r.id=a.revision_id
        JOIN difficulties d ON d.id=r.difficulty_id JOIN song_sets s ON s.id=d.set_id
        JOIN players account ON account.id=a.player_id
        WHERE a.player_id=@owner AND a.idempotency_key=@request AND a.issued_at IS NOT NULL
        """;

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? tx,
        string sql, params (string Name, object Value)[] values)
    {
        var command = new NpgsqlCommand(sql, connection, tx);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static async Task<Attempt?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction? tx,
        Guid owner, Guid request, bool locked, CancellationToken ct)
    {
        await using var command = Command(connection, tx, Select + (locked ? " FOR UPDATE OF a" : ""),
            ("owner", owner), ("request", request));
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return new(row.GetGuid(0), row.GetGuid(1), row.GetGuid(2), row.GetString(3), row.GetInt64(4),
            row.GetInt32(5), (uint)row.GetInt32(6), (uint)row.GetInt64(7), row.GetInt32(8),
            row.GetInt32(9), row.GetInt32(10), row.GetDateTime(11), row.GetDateTime(12),
            row.GetString(13), row.IsDBNull(14) ? null : row.GetString(14),
            row.IsDBNull(15) ? null : row.GetInt64(15));
    }

    internal static async Task<Attempt?> FindAsync(NpgsqlDataSource db, Guid owner, Guid request,
        CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await using(var active=Command(connection,tx,"SELECT id FROM players WHERE id=@owner AND active FOR SHARE",("owner",owner)))
            if(await active.ExecuteScalarAsync(ct) is not Guid)return null;
        var result=await FindAsync(connection,tx,owner,request,false,ct);
        await tx.CommitAsync(ct);return result;
    }

    internal static async Task<Reservation?> IssueAsync(NpgsqlDataSource db, Guid owner, Guid request,
        Guid revision, int rate, uint flags, CancellationToken ct, bool abandon = false)
    {
        if (owner == Guid.Empty || request == Guid.Empty || revision == Guid.Empty ||
            !WorkerContract.ValidScoreSettings(rate, flags, 0))
            throw new ArgumentException("Invalid attempt settings.");
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await IngressAdmission.LockAsync(connection, tx, owner, ct);

        var existing = await FindAsync(connection, tx, owner, request, true, ct);
        if (existing is not null)
        {
            if (existing.RevisionId != revision || existing.RatePercent != rate || existing.ModFlags != flags)
                throw new Conflict();
            if (abandon) existing = await AbandonLockedAsync(connection, tx, owner, request, existing, ct);
            await tx.CommitAsync(ct);
            return new(existing, false);
        }
        // Old synthetic rows are not issuable sessions and cannot be reused.
        await using (var legacy = Command(connection, tx,
            "SELECT EXISTS(SELECT 1 FROM attempts WHERE player_id=@owner AND idempotency_key=@request)",
            ("owner", owner), ("request", request)))
            if (await legacy.ExecuteScalarAsync(ct) is true) throw new Conflict();

        // A tombstone is scoped to the owner, not to the existence or
        // visibility of its opaque revision UUID. Never expose a hidden map.
        bool tombstone = false;
        await using (var frozen = Command(connection, tx, """
            SELECT revision_id,rate_percent,mod_flags FROM attempt_tombstones
            WHERE player_id=@owner AND request_id=@request
            """, ("owner", owner), ("request", request)))
        await using (var row = await frozen.ExecuteReaderAsync(ct))
            if (await row.ReadAsync(ct))
            {
                if (!abandon || row.GetGuid(0)!=revision || row.GetInt32(1)!=rate ||
                    row.GetInt32(2)!=(int)flags) throw new Conflict();
                tombstone=true;
            }
        if (tombstone)
        {
            await tx.CommitAsync(ct);
            return null;
        }
        // Recent reservations bound abuse, even for terminal tombstones.
        await using (var recent = Command(connection, tx, """
            SELECT count(*),count(*) FILTER (WHERE player_id=@owner) FROM (
                SELECT player_id FROM attempts WHERE issued_at>now()-interval '24 hours'
                UNION ALL
                SELECT player_id FROM attempt_tombstones WHERE created_at>now()-interval '24 hours'
            ) recent
            """, ("owner", owner)))
        await using (var row = await recent.ExecuteReaderAsync(ct))
            if (!await row.ReadAsync(ct) || row.GetInt64(0)>=MaxDailyIssued ||
                row.GetInt64(1)>=MaxOwnerDailyIssued) throw new Capacity();
        if (abandon)
        {
            await using var insert = Command(connection, tx, """
                INSERT INTO attempt_tombstones(player_id,request_id,revision_id,rate_percent,mod_flags)
                VALUES (@owner,@request,@revision,@rate,@flags)
                """, ("owner",owner),("request",request),("revision",revision),
                ("rate",rate),("flags",(int)flags));
            await insert.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return null;
        }

        long visibilityVersion;
        await using (var map = Command(connection, tx, $"""
            SELECT s.visibility_version FROM revisions r
            JOIN map_publications p ON p.id=r.package_publication_id
            JOIN difficulties d ON d.id=r.difficulty_id AND d.set_id=p.set_id
            JOIN song_sets s ON s.id=d.set_id AND s.visibility='published'
            WHERE r.id=@revision AND r.is_current AND r.publication='published'
                AND r.difficulty_version=@version AND ({MapDelivery.Deliverable})
            FOR SHARE OF r,s
            """, ("revision", revision), ("version", WorkerContract.DifficultyVersion)))
        {
            if (await map.ExecuteScalarAsync(ct) is not long epoch) throw new Missing();
            visibilityVersion=epoch;
        }

        // Verified replays are immutable score history, not unfinished
        // admission reservations. Keep their bytes and daily request history.
        await using (var quota = Command(connection, tx, """
            WITH retained AS (
                SELECT a.player_id, a.state, a.expires_at,
                    r.publication='published' AND s.visibility='published'
                        AND a.visibility_version=s.visibility_version AND a.account_epoch=account.account_epoch AS visible
                FROM attempts a JOIN revisions r ON r.id=a.revision_id
                JOIN difficulties d ON d.id=r.difficulty_id JOIN song_sets s ON s.id=d.set_id
                JOIN players account ON account.id=a.player_id
                WHERE a.issued_at IS NOT NULL AND ((a.replay_sha256 IS NOT NULL AND a.state<>'verified' AND a.raw_released_at IS NULL) OR
                    (a.state='issued' AND a.expires_at>now() AND r.publication='published'
                        AND s.visibility='published' AND a.visibility_version=s.visibility_version AND a.account_epoch=account.account_epoch))
            )
            SELECT count(*), count(*) FILTER (WHERE player_id=@owner),
                count(*) FILTER (WHERE player_id=@owner AND
                    ((state IN ('issued','retryable') AND expires_at>now() AND visible) OR state IN ('uploading','queued','running')))
            FROM retained
            """, ("owner", owner)))
        await using (var row = await quota.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct) || row.GetInt64(0)>=MaxUnresolved ||
                row.GetInt64(1)>=MaxOwnerUnresolved || row.GetInt64(2)>=MaxOwnerActive)
                throw new Capacity();
        }

        uint seed = (flags & 32) == 0 ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        await using (var insert = Command(connection, tx, """
            INSERT INTO attempts(id,player_id,revision_id,idempotency_key,rate_percent,mod_flags,mod_seed,
                judgement_version,difficulty_version,performance_version,state,issued_at,expires_at,received_at,visibility_version)
            VALUES (@id,@owner,@revision,@request,@rate,@flags,@seed,@judgement,@difficulty,@performance,
                'issued',now(),now()+interval '72 hours',NULL,@visibility)
            """, ("id", Guid.NewGuid()), ("owner", owner), ("revision", revision), ("request", request),
            ("rate", rate), ("flags", (int)flags), ("seed", (long)seed),
            ("judgement", WorkerContract.JudgementVersion), ("difficulty", WorkerContract.DifficultyVersion),
            ("performance", WorkerContract.PerformanceVersion),("visibility",visibilityVersion)))
            await insert.ExecuteNonQueryAsync(ct);
        var attempt = await FindAsync(connection, tx, owner, request, false, ct)
            ?? throw new InvalidOperationException("Missing issued attempt.");
        await tx.CommitAsync(ct);
        return new(attempt, true);
    }

    // Issuance and abandonment use the same lock and immutable settings.
    // Abandonment before the original PUT creates a terminal tombstone;
    // a late PUT cannot issue a playable attempt.
    private static async Task<Attempt> AbandonLockedAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid owner, Guid request, Attempt attempt, CancellationToken ct)
    {
        if (attempt.ReplaySha256 is not null ||
            attempt.State is not ("issued" or "expired" or "revoked" or "abandoned")) throw new Conflict();
        if (attempt.State != "abandoned")
        {
            await using var update = Command(connection, tx, """
                UPDATE attempts SET state='abandoned'
                WHERE id=@id AND state='issued' AND replay_sha256 IS NULL
                """, ("id", attempt.Id));
            if (await update.ExecuteNonQueryAsync(ct) != 1) throw new Conflict();
            attempt = await FindAsync(connection, tx, owner, request, false, ct)
                ?? throw new InvalidOperationException("Missing abandoned attempt.");
        }
        return attempt;
    }

    internal static async Task<Reservation> ReserveReplayAsync(NpgsqlDataSource db, Guid owner,
        Guid request, BlobReference blob, CancellationToken ct)
    {
        if (blob.Bytes > MaxReplayBytes || blob != BlobReference.FromDigest(new(blob.Bytes, blob.Sha256)))
            throw new ArgumentException("Invalid replay reference.");
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await IngressAdmission.LockAsync(connection, tx, owner, ct);
        var attempt = await FindAsync(connection, tx, owner, request, true, ct) ?? throw new Missing();
        // The first reservation freezes identity even if its body never
        // arrives. Retrying may only send the same bytes. A concurrent PUT
        // observes uploading; it cannot obtain a second writer.
        if (attempt.State is "abandoned" or "revoked" or "expired") throw new Conflict();
        var retry = attempt.State == "retryable";
        if (attempt.ReplaySha256 is not null)
        {
            if (attempt.ReplaySha256 != blob.Sha256 || attempt.ReplayBytes != blob.Bytes) throw new Conflict();
            if (attempt.State == "expired") throw new Conflict();
            if (!retry)
            {
                await tx.CommitAsync(ct);
                return new(attempt, false);
            }
        }
        if (attempt.State != "issued" && !retry) throw new Conflict();
        var additionalBytes = retry ? 0L : blob.Bytes;

        // Existing revisions remain valid for already-issued attempts after
        // a new version, unless withdrawn or the rule version is unsupported.
        await using (var visible = Command(connection, tx, """
            SELECT r.id FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
            JOIN song_sets s ON s.id=d.set_id
            JOIN attempts a ON a.id=@attempt AND a.revision_id=r.id
            WHERE r.id=@revision AND r.publication='published' AND s.visibility='published'
                AND a.visibility_version=s.visibility_version AND r.difficulty_version=@version FOR SHARE OF r,s
            """, ("revision", attempt.RevisionId), ("version", WorkerContract.DifficultyVersion),("attempt",attempt.Id)))
            if (attempt.JudgementVersion != WorkerContract.JudgementVersion ||
                attempt.DifficultyVersion != WorkerContract.DifficultyVersion ||
                attempt.PerformanceVersion != WorkerContract.PerformanceVersion ||
                await visible.ExecuteScalarAsync(ct) is not Guid) throw new Conflict();

        await using (var quota = Command(connection, tx, """
            SELECT count(*) FILTER (WHERE state IN ('uploading','queued','running')),
                count(*) FILTER (WHERE player_id=@owner AND state IN ('uploading','queued','running')),
                COALESCE(sum(replay_bytes),0)::bigint,
                COALESCE(sum(replay_bytes) FILTER (WHERE player_id=@owner),0)::bigint
            FROM attempts WHERE issued_at IS NOT NULL AND replay_sha256 IS NOT NULL
                AND state<>'verified' AND raw_released_at IS NULL
            """, ("owner", owner)))
        await using (var row = await quota.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct) || row.GetInt64(0) >= MaxReplayPending ||
                row.GetInt64(1) >= MaxOwnerReplayPending || row.GetInt64(2) > MaxUnverifiedReplayBytes - additionalBytes ||
                row.GetInt64(3) > MaxOwnerUnverifiedReplayBytes - additionalBytes)
                throw new Capacity();
        }

        if (!await IngressAdmission.HasUploadSlotAsync(connection, tx, owner, ct))
            throw new Capacity();
        await using (var update = Command(connection, tx, """
            UPDATE attempts SET state='uploading',replay_key=@key,replay_sha256=@hash,replay_bytes=@bytes,
                upload_runs=upload_runs+1
            WHERE id=@id AND state IN ('issued','retryable') AND expires_at>now() AND upload_runs<3
                AND (replay_sha256 IS NULL OR (replay_sha256=@hash AND replay_bytes=@bytes))
            """, ("id", attempt.Id), ("key", blob.Key), ("hash", blob.Sha256), ("bytes", blob.Bytes)))
            if (await update.ExecuteNonQueryAsync(ct) != 1) throw new Conflict();
        var reserved = await FindAsync(connection, tx, owner, request, false, ct)
            ?? throw new InvalidOperationException("Missing replay reservation.");
        await tx.CommitAsync(ct);
        return new(reserved, true);
    }

    internal static async Task<Attempt> CompleteReplayAsync(NpgsqlDataSource db, Guid owner, Guid request,
        bool committed, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // Match suspension's lock order (player before attempt). A writer
        // is not cancelled by stealing its reservation; it closes it here.
        long epoch;bool active;
        await using(var account=Command(connection,tx,"SELECT account_epoch,active FROM players WHERE id=@owner FOR SHARE",("owner",owner)))
        await using(var row=await account.ExecuteReaderAsync(ct))
        {
            if(!await row.ReadAsync(ct))throw new InvalidOperationException("Missing replay owner.");
            epoch=row.GetInt64(0);active=row.GetBoolean(1);
        }
        await using (var update = Command(connection, tx, """
            UPDATE attempts SET state=CASE
                    WHEN NOT @active OR account_epoch<>@epoch THEN 'failed'
                    WHEN @ok AND expires_at>now() THEN 'queued'
                    WHEN NOT @ok AND expires_at>now() AND upload_runs<3 THEN 'retryable' ELSE 'failed' END,
                received_at=CASE WHEN @ok AND expires_at>now() AND @active AND account_epoch=@epoch THEN now() ELSE NULL END
            WHERE player_id=@owner AND idempotency_key=@request AND state='uploading'
            """, ("owner", owner), ("request", request), ("ok", committed),("active",active),("epoch",epoch)))
            if (await update.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Replay reservation unavailable.");
        var attempt = await FindAsync(connection, tx, owner, request, false, ct)
            ?? throw new InvalidOperationException("Missing replay attempt.");
        await tx.CommitAsync(ct);
        return attempt;
    }

    internal static async Task<int> AbortUploadAsync(string[] args, CancellationToken ct)
    {
        if (args.Length != 2 || args[1] != "--api-stopped")
            throw new ArgumentException("Usage: abort-replay-upload ATTEMPT_UUID --api-stopped");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        await using var db = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        if (!await Database.ReadyAsync(db, budget.Token)) throw new InvalidOperationException("Database schema not ready.");
        // The operator flag is not a substitute for kernel ownership.
        using var ingress = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"))
            .TryLockIngress(exclusive: true) ?? throw new IOException("Ingress active.");
        // Preserve the frozen digest and consumed run.
        await using var command = db.CreateCommand("""
            UPDATE attempts SET state=CASE WHEN expires_at>now() AND upload_runs<3 AND EXISTS(
                SELECT 1 FROM players p WHERE p.id=player_id AND p.active AND p.account_epoch=attempts.account_epoch)
                THEN 'retryable' ELSE 'failed' END WHERE id=@id AND state='uploading'
            """);
        command.Parameters.AddWithValue("id", Guid.ParseExact(args[0], "D"));
        if (await command.ExecuteNonQueryAsync(budget.Token) != 1)
            throw new InvalidOperationException("Replay reservation unavailable.");
        return 0;
    }
}
