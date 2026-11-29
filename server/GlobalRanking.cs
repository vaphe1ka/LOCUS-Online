using Npgsql;

namespace Locus.Server;

// Reads use an indexed persistent snapshot. Rank approval remains operator-only;
// refresh after any eligibility mutation. Failure preserves the old snapshot.
internal static class GlobalRanking
{
    internal static async Task RefreshAsync(NpgsqlDataSource db,CancellationToken ct)
    {
        if (!await Database.ReadyAsync(db,ct)) throw new InvalidOperationException("Database schema not ready.");
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        async Task Execute(string sql)
        {
            await using var command=new NpgsqlCommand(sql,connection,tx);
            command.CommandTimeout=120;
            await command.ExecuteNonQueryAsync(ct);
        }
        await Execute("SELECT pg_advisory_xact_lock(1279872086)");
        await Execute("REFRESH MATERIALIZED VIEW CONCURRENTLY global_ranking_v1");
        await Execute("UPDATE global_ranking_snapshot SET refreshed_at=clock_timestamp() WHERE singleton");
        await tx.CommitAsync(ct);
    }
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
        return Results.Ok(new { rankingVersion=1,performanceVersion=1,refreshedAt,items });
    }
}
