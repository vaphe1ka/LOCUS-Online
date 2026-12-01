using Npgsql;

namespace Locus.Server;

internal static class ReadApi
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/health/live", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
        app.MapGet("/health/ready", async (NpgsqlDataSource db, CancellationToken ct) =>
        {
            try
            {
                return await Database.ReadyAsync(db, ct)
                    ? Results.Ok(new { status = "ready", schemaVersion = Database.SchemaVersion })
                    : Results.StatusCode(503);
            }
            catch (NpgsqlException) { return Results.StatusCode(503); }
            catch (TimeoutException) { return Results.StatusCode(503); }
        }).AllowAnonymous();

        var v1 = app.MapGroup("/api/v1");
        v1.MapGet("/maps", Maps).AllowAnonymous();
        v1.MapGet("/rankings/players", GlobalRanking.ListAsync).AllowAnonymous();
        v1.MapGet("/players/{id:guid}", Player).AllowAnonymous();
        v1.MapGet("/players/{id:guid}/profile", Profile).AllowAnonymous();
        v1.MapGet("/revisions/{id:guid}/leaderboard", Leaderboard).AllowAnonymous();
    }

    private sealed record MapEntry(Guid RevisionId, Guid DifficultyId, Guid SetId,
        string Title, string Artist, string Difficulty, double Stars,
        int DifficultyVersion, int KeyPresses, long AudioDurationMs, bool Ranked);

    private static Task<IResult> Maps(NpgsqlDataSource db, Guid? after,
        int? limit, CancellationToken ct) => ListMaps(db, after, limit, false, ct);

    internal static Task<IResult> DownloadableMaps(NpgsqlDataSource db, Guid? after,
        int? limit, CancellationToken ct) => ListMaps(db, after, limit, true, ct);

    private static async Task<IResult> ListMaps(NpgsqlDataSource db, Guid? after,
        int? limit, bool downloadable, CancellationToken ct)
    {
        var count = limit ?? 50;
        if (count is < 1 or > 100) return Results.BadRequest(new { error = "limit must be 1..100" });
        // Both branches are fixed server-side SQL, never request text.
        var join = downloadable
            ? "JOIN map_publications p ON p.id=r.package_publication_id AND p.set_id=d.set_id"
            : "";
        var filter = downloadable ? "AND (" + MapDelivery.Deliverable + ")" : "";
        await using var command = db.CreateCommand($"""
            SELECT r.id, d.id, s.id, s.title, s.artist, r.title,
                   r.stars, r.difficulty_version, r.key_presses, r.audio_duration_ms, r.ranked
            FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
            JOIN song_sets s ON s.id=d.set_id
            {join}
            WHERE r.is_current AND r.publication='published'
              {filter}
              AND (@after IS NULL OR r.id > @after)
            ORDER BY r.id LIMIT @limit
            """);
        command.Parameters.Add("after", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)after ?? DBNull.Value;
        command.Parameters.AddWithValue("limit", count + 1);
        await using var rows = await command.ExecuteReaderAsync(ct);
        var items = new List<MapEntry>(count + 1);
        while (await rows.ReadAsync(ct))
            items.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetGuid(2), rows.GetString(3),
                rows.GetString(4), rows.GetString(5), rows.GetDouble(6), rows.GetInt32(7),
                rows.GetInt32(8), rows.GetInt64(9), rows.GetBoolean(10)));
        var more = items.Count > count;
        if (more) items.RemoveAt(count);
        return Results.Ok(new { items, next = more ? items[^1].RevisionId : (Guid?)null });
    }

    private static async Task<IResult> Player(Guid id, NpgsqlDataSource db, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            SELECT id, display_name, created_at FROM players WHERE id=@id AND active
            """);
        command.Parameters.AddWithValue("id", id);
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return Results.NotFound();
        return Results.Ok(new { id = row.GetGuid(0), displayName = row.GetString(1),
            createdAt = row.GetDateTime(2) });
    }

    private sealed record ProfileScore(Guid AttemptId, Guid RevisionId, string Title,
        string Artist, string Difficulty, double Pp, double AccuracyPercent,
        int MaxCombo, int RatePercent, int ModFlags);

    private static async Task<IResult> Profile(Guid id, NpgsqlDataSource db, CancellationToken ct)
    {
        // One best score per active ranked competition; retain the exact
        // historical package revision on each returned score.
        // One statement snapshot covers identity, count and top results.
        await using var command = db.CreateCommand("""
            WITH active_player AS (
                SELECT id, display_name, created_at FROM players WHERE id=@id AND active
            ), best AS MATERIALIZED (
                SELECT DISTINCT ON (r.competition_id) a.id AS attempt_id, a.revision_id,
                    v.pp, v.accuracy_percent, v.max_combo, a.rate_percent, a.mod_flags
                FROM active_player p JOIN attempts a ON a.player_id=p.id
                JOIN verified_scores v ON v.attempt_id=a.id
                JOIN revisions r ON r.id=a.revision_id
                JOIN revisions active ON active.difficulty_id=r.difficulty_id AND active.is_current
                    AND active.competition_id=r.competition_id AND active.publication='published' AND active.ranked
                WHERE v.rank_approved AND v.performance_version=3 AND v.difficulty_version=6
                    AND r.publication='published' AND r.ranked
                ORDER BY r.competition_id, v.pp DESC, v.accuracy_percent DESC, a.id
            ), top_scores AS (
                SELECT * FROM best ORDER BY pp DESC, accuracy_percent DESC, attempt_id LIMIT 10
            )
            SELECT p.id,p.display_name,p.created_at,(SELECT count(*) FROM best),
                t.attempt_id,t.revision_id,COALESCE(mp.title,s.title),COALESCE(mp.artist,s.artist),
                r.title,t.pp,t.accuracy_percent,t.max_combo,t.rate_percent,t.mod_flags
            FROM active_player p
            LEFT JOIN top_scores t ON true
            LEFT JOIN revisions r ON r.id=t.revision_id
            LEFT JOIN difficulties d ON d.id=r.difficulty_id
            LEFT JOIN song_sets s ON s.id=d.set_id
            LEFT JOIN map_publications mp ON mp.id=r.package_publication_id
            ORDER BY t.pp DESC,t.accuracy_percent DESC,t.attempt_id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var rows = await command.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) return Results.NotFound();
        var name = rows.GetString(1);
        var createdAt = rows.GetDateTime(2);
        var rankedRevisions = rows.GetInt64(3);
        var items = new List<ProfileScore>(10);
        do
        {
            if (!rows.IsDBNull(4))
                items.Add(new(rows.GetGuid(4),rows.GetGuid(5),rows.GetString(6),rows.GetString(7),
                    rows.GetString(8),rows.GetDouble(9),rows.GetDouble(10),rows.GetInt32(11),
                    rows.GetInt32(12),rows.GetInt32(13)));
        } while (await rows.ReadAsync(ct));
        return Results.Ok(new { id, displayName=name, createdAt, performanceVersion=WorkerContract.PerformanceVersion, rankedRevisions, items });
    }

    private sealed record ScoreEntry(Guid AttemptId, Guid PlayerId, string DisplayName,
        double Pp, double AccuracyPercent, int MaxCombo, int RatePercent, int ModFlags);

    private static async Task<IResult> Leaderboard(Guid id, NpgsqlDataSource db,
        int? limit, CancellationToken ct)
    {
        var count = limit ?? 50;
        if (count is < 1 or > 100) return Results.BadRequest(new { error = "limit must be 1..100" });
        // One read transaction gives the visibility check and list one snapshot.
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await using var visible = new NpgsqlCommand(
            "SELECT competition_id FROM revisions WHERE id=@id AND publication='published' AND ranked",
            connection, tx);
        visible.Parameters.AddWithValue("id", id);
        if (await visible.ExecuteScalarAsync(ct) is not Guid competition) return Results.NotFound();
        await using var command = new NpgsqlCommand("""
            SELECT attempt_id, player_id, display_name, pp, accuracy_percent, max_combo, rate_percent, mod_flags
            FROM (
                SELECT DISTINCT ON (a.player_id) a.id AS attempt_id, a.player_id, p.display_name,
                    v.pp, v.accuracy_percent, v.max_combo, a.rate_percent, a.mod_flags
                FROM verified_scores v JOIN attempts a ON a.id=v.attempt_id
                JOIN players p ON p.id=a.player_id
                JOIN revisions scored ON scored.id=a.revision_id
                WHERE scored.competition_id=@competition AND scored.publication='published' AND scored.ranked
                  AND v.rank_approved AND p.active
                  AND v.performance_version=3 AND v.difficulty_version=6
                ORDER BY a.player_id, v.pp DESC, v.accuracy_percent DESC, a.id
            ) best ORDER BY pp DESC, accuracy_percent DESC, attempt_id LIMIT @limit
            """, connection, tx);
        command.Parameters.AddWithValue("competition", competition);
        command.Parameters.AddWithValue("limit", count);
        await using var rows = await command.ExecuteReaderAsync(ct);
        var items = new List<ScoreEntry>(count);
        while (await rows.ReadAsync(ct))
            items.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetString(2), rows.GetDouble(3),
                rows.GetDouble(4), rows.GetInt32(5), rows.GetInt32(6), rows.GetInt32(7)));
        await rows.DisposeAsync();
        await tx.CommitAsync(ct);
        return Results.Ok(new { revisionId = id, performanceVersion = WorkerContract.PerformanceVersion, items });
    }
}
