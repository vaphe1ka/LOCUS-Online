using Npgsql;

namespace Locus.Server;

// Reads use an indexed persistent snapshot. Rank approval remains operator-only;
// ranking policy refreshes in the same transaction as supported mutations.
internal static class GlobalRanking
{
    internal static async Task RefreshAsync(NpgsqlDataSource db,CancellationToken ct)
    {
        if (!await Database.ReadyAsync(db,ct)) throw new InvalidOperationException("Database schema not ready.");
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await LockAsync(connection,tx,ct);
        await RefreshLockedAsync(connection,tx,ct);
        await tx.CommitAsync(ct);
    }

    // All ranking writers take this lock before player/revision/attempt locks.
    internal static async Task LockAsync(NpgsqlConnection connection,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var command=new NpgsqlCommand("SELECT pg_advisory_xact_lock(1279872086)",connection,tx);
        command.CommandTimeout=120;
        await command.ExecuteNonQueryAsync(ct);
    }

    // All projection writes and their snapshot timestamp are part of the
    // authoritative mutation transaction. Readers see old or new, never a gap.
    private static async Task StampAsync(NpgsqlConnection connection,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var stamp=new NpgsqlCommand(
            "UPDATE global_ranking_snapshot SET refreshed_at=clock_timestamp() WHERE singleton",connection,tx);
        if(await stamp.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Missing ranking snapshot.");
    }

    // Operator recovery/rebuild. Keep MVCC semantics; TRUNCATE is not MVCC-safe.
    internal static async Task RefreshLockedAsync(NpgsqlConnection connection,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var rebuild=new NpgsqlCommand("""
            DELETE FROM global_ranking_v1;
            INSERT INTO global_ranking_v1(player_id,ranked_difficulties,total_pp)
            SELECT player_id,ranked_difficulties,total_pp FROM global_ranking_computed_v1;
            """,connection,tx);
        rebuild.CommandTimeout=120;
        await rebuild.ExecuteNonQueryAsync(ct);
        await StampAsync(connection,tx,ct);
    }

    internal static async Task RefreshPlayerLockedAsync(NpgsqlConnection connection,NpgsqlTransaction tx,Guid player,CancellationToken ct)
    {
        await using var update=new NpgsqlCommand("""
            DELETE FROM global_ranking_v1 WHERE player_id=@player;
            INSERT INTO global_ranking_v1(player_id,ranked_difficulties,total_pp)
            SELECT player_id,ranked_difficulties,total_pp FROM global_ranking_computed_v1 WHERE player_id=@player;
            """,connection,tx);
        update.Parameters.AddWithValue("player",player);
        await update.ExecuteNonQueryAsync(ct);
        await StampAsync(connection,tx,ct);
    }

    internal static async Task RefreshScoreLockedAsync(NpgsqlConnection connection,NpgsqlTransaction tx,Guid attempt,CancellationToken ct)
    {
        await using var select=new NpgsqlCommand("SELECT player_id FROM attempts WHERE id=@id",connection,tx);
        select.Parameters.AddWithValue("id",attempt);
        if(await select.ExecuteScalarAsync(ct) is not Guid owner)
            throw new InvalidOperationException("Missing score owner.");
        await RefreshPlayerLockedAsync(connection,tx,owner,ct);
    }

    // Only fixed internal query fragments are used here, never HTTP/CLI text.
    // Recompute affected owners entirely in PostgreSQL, without allocating an
    // unbounded owner list in the server or refreshing unrelated players.
    private static async Task RefreshAffectedLockedAsync(NpgsqlConnection connection,NpgsqlTransaction tx,
        string predicate,string parameter,object value,CancellationToken ct)
    {
        var affected=$"""
            SELECT DISTINCT a.player_id FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
            JOIN attempts a ON a.revision_id=r.id JOIN verified_scores v ON v.attempt_id=a.id
            WHERE v.rank_approved AND ({predicate})
            """;
        await using var update=new NpgsqlCommand($"""
            DELETE FROM global_ranking_v1 WHERE player_id IN ({affected});
            INSERT INTO global_ranking_v1(player_id,ranked_difficulties,total_pp)
            SELECT projected.player_id,projected.ranked_difficulties,projected.total_pp
            FROM ({affected}) affected
            CROSS JOIN LATERAL (
                SELECT player_id,ranked_difficulties,total_pp FROM global_ranking_computed_v1
                WHERE player_id=affected.player_id OFFSET 0
            ) projected;
            """,connection,tx);
        update.Parameters.AddWithValue(parameter,value);
        update.CommandTimeout=120;
        await update.ExecuteNonQueryAsync(ct);
        await StampAsync(connection,tx,ct);
    }
    internal static Task RefreshRevisionLockedAsync(NpgsqlConnection connection,NpgsqlTransaction tx,Guid revision,CancellationToken ct) =>
        RefreshAffectedLockedAsync(connection,tx,"r.competition_id=(SELECT competition_id FROM revisions WHERE id=@revision)",
            "revision",revision,ct);
    internal static Task RefreshCompetitionsLockedAsync(NpgsqlConnection connection,NpgsqlTransaction tx,Guid[] competitions,CancellationToken ct) =>
        RefreshAffectedLockedAsync(connection,tx,"r.competition_id=ANY(@competitions)","competitions",competitions,ct);
    internal static Task RefreshSetLockedAsync(NpgsqlConnection connection,NpgsqlTransaction tx,Guid set,CancellationToken ct) =>
        RefreshAffectedLockedAsync(connection,tx,"d.set_id=@set","set",set,ct);

    private sealed record Entry(Guid PlayerId,string DisplayName,double TotalPp,long RankedDifficulties);
    internal static async Task<IResult> ListAsync(NpgsqlDataSource db,int? limit,CancellationToken ct)
    {
        var count=limit??50;
        if(count is <1 or >100)return Results.BadRequest();
        // Disabled identities disappear even before the next refresh.
        await using var command=db.CreateCommand("""
            WITH top_players AS (
                SELECT g.player_id,p.display_name,g.total_pp,g.ranked_difficulties
                FROM global_ranking_v1 g JOIN players p ON p.id=g.player_id AND p.active
                ORDER BY g.total_pp DESC,g.player_id LIMIT @limit
            )
            SELECT s.refreshed_at,t.player_id,t.display_name,t.total_pp::double precision,t.ranked_difficulties
            FROM global_ranking_snapshot s LEFT JOIN top_players t ON true
            WHERE s.singleton ORDER BY t.total_pp DESC,t.player_id
            """);
        command.Parameters.AddWithValue("limit",count);
        await using var rows=await command.ExecuteReaderAsync(ct);
        if(!await rows.ReadAsync(ct))return Results.StatusCode(503);
        var refreshedAt=rows.GetDateTime(0);
        var items=new List<Entry>(count);
        do {
            if(!rows.IsDBNull(1))items.Add(new(rows.GetGuid(1),rows.GetString(2),rows.GetDouble(3),rows.GetInt64(4)));
        } while(await rows.ReadAsync(ct));
        return Results.Ok(new { rankingVersion=1,performanceVersion=WorkerContract.PerformanceVersion,refreshedAt,items });
    }
}
