using Npgsql;
using NpgsqlTypes;

namespace Locus.Server;

// Private verified history, not a leaderboard or PP aggregation.
// Use immutable publication metadata and the authenticated owner.
internal static class ScoreHistory
{
    private sealed record Entry(Guid AttemptId, Guid RequestId, Guid RevisionId,
        string Title, string Artist, string Difficulty, int RatePercent, int ModFlags,
        long ModSeed, int JudgementVersion, int DifficultyVersion, int PerformanceVersion,
        double Stars, double Pp, double AccuracyPercent, int MaxCombo,
        int Perfect, int Good, int Bad, int Miss, bool RankApproved, DateTime VerifiedAt);

    internal static async Task<IResult> ListAsync(NpgsqlDataSource db, Guid owner,
        Guid? after, int? limit, CancellationToken ct)
    {
        var count = limit ?? 50;
        if (count is < 1 or > 100 || after == Guid.Empty) return Results.BadRequest();
        // Cursor and page share one statement snapshot. The owner index
        // and retained-attempt quota bound the private slice. Group formula
        // versions instead of comparing incomparable PP.
        await using var command = db.CreateCommand("""
            WITH owned AS MATERIALIZED (
                SELECT a.id AS attempt_id, a.idempotency_key AS request_id, a.revision_id,
                    mp.title, mp.artist, r.title AS difficulty, a.rate_percent, a.mod_flags,
                    a.mod_seed, a.judgement_version, v.difficulty_version, v.performance_version,
                    v.stars, v.pp, v.accuracy_percent, v.max_combo,
                    v.perfect, v.good, v.bad, v.miss, v.rank_approved, v.verified_at
                FROM attempts a
                JOIN players p ON p.id=a.player_id AND p.active
                JOIN effective_verified_scores v ON v.attempt_id=a.id
                JOIN revisions r ON r.id=a.revision_id
                JOIN map_publications mp ON mp.id=r.package_publication_id
                WHERE a.player_id=@owner AND a.state='verified'
            )
            SELECT * FROM owned o
            WHERE @after IS NULL OR
                (-o.performance_version,-o.pp,-o.accuracy_percent,o.attempt_id) >
                (SELECT -c.performance_version,-c.pp,-c.accuracy_percent,c.attempt_id
                 FROM owned c WHERE c.attempt_id=@after)
            ORDER BY performance_version DESC, pp DESC, accuracy_percent DESC, attempt_id
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.Add("after", NpgsqlDbType.Uuid).Value = (object?)after ?? DBNull.Value;
        command.Parameters.AddWithValue("limit", count + 1);
        await using var rows = await command.ExecuteReaderAsync(ct);
        var items = new List<Entry>(count + 1);
        while (await rows.ReadAsync(ct))
            items.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetGuid(2),
                rows.GetString(3), rows.GetString(4), rows.GetString(5), rows.GetInt32(6),
                rows.GetInt32(7), rows.GetInt64(8), rows.GetInt32(9), rows.GetInt32(10),
                rows.GetInt32(11), rows.GetDouble(12), rows.GetDouble(13), rows.GetDouble(14),
                rows.GetInt32(15), rows.GetInt32(16), rows.GetInt32(17), rows.GetInt32(18),
                rows.GetInt32(19), rows.GetBoolean(20), rows.GetDateTime(21)));
        var more = items.Count > count;
        if (more) items.RemoveAt(count);
        return Results.Ok(new { items, next = more ? items[^1].AttemptId : (Guid?)null });
    }
}
