using System.Text;
using Npgsql;

namespace Locus.Server;

internal static class ReadApi
{
    internal static void Map(WebApplication app)
    {
        // Only resolve the storage service for the explicit separated
        // deployment, not for read-only/offline development.
        var broker=app.Configuration.GetValue<bool>("Deployment:SeparatedObjectStore")
            ? app.Services.GetRequiredService<IIngressBlobStore>() as BrokerBlobStore : null;
        app.MapGet("/health/live", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
        app.MapGet("/health/ready", async (HttpContext http,NpgsqlDataSource db, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl="no-store";
            try
            {
                if(!await Database.ReadyAsync(db,ct))return Results.StatusCode(503);
                if(broker is not null)
                {
                    using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromSeconds(3));
                    await broker.CheckAsync(budget.Token);
                }
                return Results.Ok(new { status = "ready", schemaVersion = Database.SchemaVersion });
            }
            catch (NpgsqlException) { return Results.StatusCode(503); }
            catch (TimeoutException) { return Results.StatusCode(503); }
            catch (IOException) { return Results.StatusCode(503); }
            catch (OperationCanceledException) { return Results.StatusCode(503); }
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
        int DifficultyVersion, int KeyPresses, long AudioDurationMs, bool Ranked,
        string Mapper, Guid OwnerId, string OwnerName);

    private static MapEntry ReadMap(NpgsqlDataReader rows) =>
        new(rows.GetGuid(0),rows.GetGuid(1),rows.GetGuid(2),rows.GetString(3),
            rows.GetString(4),rows.GetString(5),rows.GetDouble(6),rows.GetInt32(7),
            rows.GetInt32(8),rows.GetInt64(9),rows.GetBoolean(10),rows.GetString(11),
            rows.GetGuid(12),rows.GetString(13));

    private const string MapColumns = """
        r.id,d.id,s.id,s.title,s.artist,r.title,r.stars,r.difficulty_version,
        r.key_presses,r.audio_duration_ms,r.ranked,s.mapper,o.id,o.display_name
        """;
    private const string MapJoins = """
        FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
        JOIN song_sets s ON s.id=d.set_id JOIN players o ON o.id=s.owner_id
        """;
    private const string PublicMap = "r.is_current AND r.publication='published' AND s.visibility='published'";
    private const string DeliveryJoin = "JOIN map_publications p ON p.id=r.package_publication_id AND p.set_id=d.set_id";

    private static int RuneCount(string value)
    {
        var count=0;
        foreach(var rune in value.EnumerateRunes()){_=rune;++count;}
        return count;
    }

    private static Task<IResult> Maps(NpgsqlDataSource db, Guid? after,
        int? limit,string? q,string? status,double? minStars,double? maxStars,string? sort,Guid? setId,
        CancellationToken ct) => ListMaps(db,after,limit,q,status,minStars,maxStars,sort,setId,false,ct);

    internal static Task<IResult> DownloadableMaps(NpgsqlDataSource db, Guid? after,
        int? limit,string? q,string? status,double? minStars,double? maxStars,string? sort,Guid? setId,
        CancellationToken ct) => ListMaps(db,after,limit,q,status,minStars,maxStars,sort,setId,true,ct);

    private static async Task<IResult> ListMaps(NpgsqlDataSource db,Guid? after,int? limit,
        string? q,string? status,double? minStars,double? maxStars,string? sort,Guid? setId,
        bool downloadable,CancellationToken ct)
    {
        var count=limit??50;
        q=q?.Trim()??"";
        status??="all";sort??="id";
        if(count is <1 or >100 || after==Guid.Empty || setId==Guid.Empty ||
            q.Length>256 || q.Any(char.IsControl) || System.Text.Encoding.UTF8.GetByteCount(q)>512 ||
            RuneCount(q)>128 || status is not ("all" or "ranked" or "unranked") ||
            sort is not ("id" or "stars-asc" or "stars-desc") ||
            (minStars is double min && (!double.IsFinite(min)||min<0||min>100000)) ||
            (maxStars is double max && (!double.IsFinite(max)||max<0||max>100000)) ||
            minStars>maxStars) return Results.BadRequest();

        var join=downloadable?DeliveryJoin:"";
        var where=PublicMap+(downloadable?" AND ("+MapDelivery.Deliverable+")":"");
        // Construct solely from fixed predicates; literal LIKE metacharacters
        // are escaped before binding. NFC and lower use the database locale.
        if(q.Length!=0)where+=" AND s.search_text LIKE lower(normalize(@pattern,NFC))";
        if(status!="all")where+=" AND r.ranked=@ranked";
        if(minStars.HasValue)where+=" AND r.stars>=@min";
        if(maxStars.HasValue)where+=" AND r.stars<=@max";
        if(setId.HasValue)where+=" AND s.id=@set";
        var order=sort switch {"stars-asc"=>"r.stars,r.id","stars-desc"=>"r.stars DESC,r.id DESC",_=>"r.id"};
        var cursor=sort switch {
            "stars-asc"=>"(r.stars,r.id) > (SELECT stars,id FROM anchor)",
            "stars-desc"=>"(r.stars,r.id) < (SELECT stars,id FROM anchor)",
            _=>"r.id>@after"};
        // The anchor is checked against the exact filtered live catalog in
        // the same statement. An obsolete cursor returns an empty page;
        // the caller can refresh instead of guessing its old sort position.
        var anchor=after.HasValue?$"WITH anchor AS (SELECT r.id,r.stars {MapJoins} {join} WHERE {where} AND r.id=@after)":"";
        var continuation=after.HasValue?$" AND EXISTS(SELECT 1 FROM anchor) AND {cursor}":"";
        await using var command=db.CreateCommand($"""
            {anchor}
            SELECT {MapColumns} {MapJoins} {join}
            WHERE {where} {continuation}
            ORDER BY {order} LIMIT @limit
            """);
        if(after.HasValue)command.Parameters.AddWithValue("after",after.Value);
        if(q.Length!=0)command.Parameters.AddWithValue("pattern","%"+q.Replace("\\","\\\\").Replace("%","\\%").Replace("_","\\_")+"%");
        if(status!="all")command.Parameters.AddWithValue("ranked",status=="ranked");
        if(minStars.HasValue)command.Parameters.AddWithValue("min",minStars.Value);
        if(maxStars.HasValue)command.Parameters.AddWithValue("max",maxStars.Value);
        if(setId.HasValue)command.Parameters.AddWithValue("set",setId.Value);
        command.Parameters.AddWithValue("limit",count+1);
        await using var rows=await command.ExecuteReaderAsync(ct);
        var items=new List<MapEntry>(count+1);
        while(await rows.ReadAsync(ct))items.Add(ReadMap(rows));
        var more=items.Count>count;
        if(more)items.RemoveAt(count);
        return Results.Ok(new {items,next=more?items[^1].RevisionId:(Guid?)null});
    }

    private sealed record SetDifficulty(Guid RevisionId,Guid DifficultyId,string AuthoringDifficultyId,
        string Difficulty,double Stars,int DifficultyVersion,int KeyPresses,long AudioDurationMs,bool Ranked);

    private static SetDifficulty ReadSetDifficulty(MapEntry d,string authoringId) =>
        new(d.RevisionId,d.DifficultyId,authoringId,d.Difficulty,d.Stars,d.DifficultyVersion,
            d.KeyPresses,d.AudioDurationMs,d.Ranked);

    internal static async Task<IResult> SetDetail(Guid id,NpgsqlDataSource db,CancellationToken ct)
    {
        if(id==Guid.Empty)return Results.BadRequest();
        await using var command=db.CreateCommand($"""
            SELECT {MapColumns},s.tags,p.id,p.archive_bytes,p.thumbnail_sha256,d.authoring_id
            {MapJoins} {DeliveryJoin}
            WHERE {PublicMap} AND s.id=@set AND ({MapDelivery.Deliverable})
            ORDER BY r.stars,r.id LIMIT 255
            """);
        command.Parameters.AddWithValue("set",id);
        await using var rows=await command.ExecuteReaderAsync(ct);
        if(!await rows.ReadAsync(ct))return Results.NotFound();
        var first=ReadMap(rows);
        var tags=rows.GetFieldValue<string[]>(14);
        var publicationId=rows.GetGuid(15);
        var archiveBytes=rows.GetInt64(16);
        var thumbnailSha256=rows.IsDBNull(17)?null:rows.GetString(17);
        var difficulties=new List<SetDifficulty>{ReadSetDifficulty(first,rows.GetString(18))};
        while(await rows.ReadAsync(ct))
        {
            if(rows.GetGuid(15)!=publicationId||difficulties.Count>=254)
                throw new InvalidOperationException("Invalid current set snapshot.");
            difficulties.Add(ReadSetDifficulty(ReadMap(rows),rows.GetString(18)));
        }
        return Results.Ok(new {setId=id,publicationId,first.Title,first.Artist,first.Mapper,
            first.OwnerId,first.OwnerName,tags,archiveBytes,thumbnailSha256,difficulties});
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

    private static async Task<IResult> Profile(Guid id, NpgsqlDataSource db, bool? history,Guid? after,CancellationToken ct)
    {
        var showHistory=history==true;
        if(after==Guid.Empty||(!showHistory&&after.HasValue))return Results.BadRequest();
        // One best score per active ranked competition; retain the exact
        // historical package revision on each returned score.
        // One statement snapshot covers identity, count, global rank and top results.
        await using var command = db.CreateCommand("""
            WITH active_player AS (
                SELECT id, display_name, created_at FROM players WHERE id=@id AND active
            ), best AS MATERIALIZED (
                SELECT attempt_id,revision_id,pp,accuracy_percent,max_combo,rate_percent,mod_flags
                FROM ranked_best_v1 WHERE player_id=@id
            ), owned_history AS MATERIALIZED (
                SELECT id,revision_id,rate_percent,mod_flags
                FROM attempts WHERE @history AND player_id=@id AND state='verified'
                    AND EXISTS(SELECT 1 FROM active_player)
            ), public_history AS MATERIALIZED (
                SELECT a.id AS attempt_id,a.revision_id,v.pp,v.accuracy_percent,v.max_combo,a.rate_percent,a.mod_flags
                FROM owned_history a
                JOIN LATERAL (
                    SELECT pp,accuracy_percent,max_combo FROM effective_verified_scores
                    WHERE attempt_id=a.id AND board_approved
                        AND performance_version=@performance AND difficulty_version=@difficulty
                    OFFSET 0
                ) v ON true
                JOIN revisions r ON r.id=a.revision_id JOIN difficulties d ON d.id=r.difficulty_id
                JOIN song_sets s ON s.id=d.set_id
                WHERE r.publication='published' AND s.visibility='published'
            ), candidates AS (
                SELECT * FROM best WHERE NOT @history
                UNION ALL SELECT * FROM public_history h WHERE NOT @hasAfter OR
                    (-h.pp,-h.accuracy_percent,h.attempt_id)>
                    (SELECT -c.pp,-c.accuracy_percent,c.attempt_id FROM public_history c WHERE c.attempt_id=@after)
            ), top_scores AS (
                SELECT * FROM candidates ORDER BY pp DESC, accuracy_percent DESC, attempt_id LIMIT @limit
            ), projection AS (
                SELECT g.total_pp,g.ranked_difficulties,
                    1 + (SELECT count(*) FROM global_ranking_v1 a
                        JOIN players ap ON ap.id=a.player_id AND ap.active
                        WHERE a.total_pp>g.total_pp)
                      + (SELECT count(*) FROM global_ranking_v1 a
                        JOIN players ap ON ap.id=a.player_id AND ap.active
                        WHERE a.total_pp=g.total_pp AND a.player_id<g.player_id) AS position
                FROM global_ranking_v1 g WHERE g.player_id=@id
            )
            SELECT p.id,p.display_name,p.created_at,(SELECT count(*) FROM best),
                t.attempt_id,t.revision_id,COALESCE(mp.title,s.title),COALESCE(mp.artist,s.artist),
                r.title,t.pp,t.accuracy_percent,t.max_combo,t.rate_percent,t.mod_flags,
                COALESCE(g.total_pp,0)::double precision,g.position,g.ranked_difficulties
            FROM active_player p
            LEFT JOIN projection g ON true
            LEFT JOIN top_scores t ON true
            LEFT JOIN revisions r ON r.id=t.revision_id
            LEFT JOIN difficulties d ON d.id=r.difficulty_id
            LEFT JOIN song_sets s ON s.id=d.set_id
            LEFT JOIN map_publications mp ON mp.id=r.package_publication_id
            ORDER BY t.pp DESC,t.accuracy_percent DESC,t.attempt_id
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("history",showHistory);
        command.Parameters.AddWithValue("hasAfter",after.HasValue);
        command.Parameters.AddWithValue("after",after??Guid.Empty);
        command.Parameters.AddWithValue("performance",WorkerContract.PerformanceVersion);
        command.Parameters.AddWithValue("difficulty",WorkerContract.DifficultyVersion);
        command.Parameters.AddWithValue("limit",showHistory?11:10);
        await using var rows = await command.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) return Results.NotFound();
        var name = rows.GetString(1);
        var createdAt = rows.GetDateTime(2);
        var rankedRevisions = rows.GetInt64(3);
        var totalPp = rows.GetDouble(14);
        long? rank = rows.IsDBNull(15) ? null : rows.GetInt64(15);
        var projectedCount = rows.IsDBNull(16) ? 0L : rows.GetInt64(16);
        // Supported writes update the projection in the same transaction.
        // Fail closed on detected drift from out-of-band database edits.
        if (rankedRevisions != projectedCount || (rankedRevisions > 0) != rank.HasValue)
            return Results.StatusCode(503);
        var items = new List<ProfileScore>(10);
        do
        {
            if (!rows.IsDBNull(4))
                items.Add(new(rows.GetGuid(4),rows.GetGuid(5),rows.GetString(6),rows.GetString(7),
                    rows.GetString(8),rows.GetDouble(9),rows.GetDouble(10),rows.GetInt32(11),
                    rows.GetInt32(12),rows.GetInt32(13)));
        } while (await rows.ReadAsync(ct));
        var more=items.Count>10;
        if(more)items.RemoveAt(10);
        return Results.Ok(new { id, displayName=name, createdAt, performanceVersion=WorkerContract.PerformanceVersion, rankingVersion=1, totalPp, rank, rankedRevisions, history=showHistory, next=more?items[^1].AttemptId:(Guid?)null, items });
    }

    private sealed record ScoreEntry(Guid AttemptId, Guid PlayerId, string DisplayName,
        double Pp, double AccuracyPercent, int MaxCombo, int RatePercent, int ModFlags, bool RankApproved);

    private static async Task<IResult> Leaderboard(Guid id, NpgsqlDataSource db,
        int? limit,Guid? after,Guid? playerId,int? ratePercent,uint? modFlags,CancellationToken ct)
    {
        var count = limit ?? 50;
        if(count is <1 or >100 || after==Guid.Empty || playerId==Guid.Empty ||
            !WorkerContract.ValidScoreSettings(ratePercent??100,modFlags??0,0))return Results.BadRequest();
        // One read transaction gives the visibility check and list one snapshot.
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await using var visible = new NpgsqlCommand(
            """
            SELECT r.competition_id,r.ranked FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
            JOIN song_sets s ON s.id=d.set_id
            WHERE r.id=@id AND r.publication='published' AND s.visibility='published'
            """,
            connection, tx);
        visible.Parameters.AddWithValue("id", id);
        Guid competition;
        bool ranked;
        await using(var row=await visible.ExecuteReaderAsync(ct))
        {
            if(!await row.ReadAsync(ct))return Results.NotFound();
            competition=row.GetGuid(0);ranked=row.GetBoolean(1);
        }
        // Filter before choosing one best score per player. The cursor is
        // accepted only while it is a member of this exact live category.
        await using var command = new NpgsqlCommand("""
            WITH best AS MATERIALIZED (
                SELECT DISTINCT ON (a.player_id) a.id AS attempt_id, a.player_id, p.display_name,
                    v.pp, v.accuracy_percent, v.max_combo, a.rate_percent, a.mod_flags,v.rank_approved
                FROM revisions scored JOIN attempts a ON a.revision_id=scored.id
                JOIN effective_verified_scores v ON v.attempt_id=a.id JOIN players p ON p.id=a.player_id
                WHERE scored.competition_id=@competition AND scored.publication='published'
                  AND v.board_approved AND p.active
                  AND v.performance_version=@performanceVersion AND v.difficulty_version=@difficultyVersion
                  AND (@rate=0 OR a.rate_percent=@rate) AND (@flags=-1 OR a.mod_flags=@flags)
                ORDER BY a.player_id, v.pp DESC, v.accuracy_percent DESC, a.id
            ), ordered AS MATERIALIZED (
                SELECT *,row_number() OVER(ORDER BY pp DESC,accuracy_percent DESC,attempt_id) AS position
                FROM best
            ), anchor AS (
                SELECT position FROM ordered WHERE attempt_id=@after
            ), own AS (
                SELECT (SELECT position FROM ordered WHERE player_id=@player) AS own_rank
            )
            SELECT own.own_rank,page.attempt_id,page.player_id,page.display_name,page.pp,
                page.accuracy_percent,page.max_combo,page.rate_percent,page.mod_flags,page.rank_approved,page.position
            FROM own LEFT JOIN LATERAL (
                SELECT * FROM ordered
                WHERE NOT @hasAfter OR position>(SELECT position FROM anchor)
                ORDER BY position LIMIT @limit
            ) page ON true ORDER BY page.position
            """,connection,tx);
        command.Parameters.AddWithValue("competition",competition);
        command.Parameters.AddWithValue("performanceVersion",WorkerContract.PerformanceVersion);
        command.Parameters.AddWithValue("difficultyVersion",WorkerContract.DifficultyVersion);
        command.Parameters.AddWithValue("rate",ratePercent??0);
        command.Parameters.AddWithValue("flags",modFlags.HasValue?(int)modFlags.Value:-1);
        command.Parameters.AddWithValue("after",after??Guid.Empty);
        command.Parameters.AddWithValue("hasAfter",after.HasValue);
        command.Parameters.AddWithValue("player",playerId??Guid.Empty);
        command.Parameters.AddWithValue("limit",count+1);
        await using var rows=await command.ExecuteReaderAsync(ct);
        var items=new List<ScoreEntry>(count+1);
        long? ownRank=null;
        long firstRank=0;
        while(await rows.ReadAsync(ct))
        {
            if(!rows.IsDBNull(0))ownRank=rows.GetInt64(0);
            if(rows.IsDBNull(1))continue;
            if(items.Count==0)firstRank=rows.GetInt64(10);
            items.Add(new(rows.GetGuid(1),rows.GetGuid(2),rows.GetString(3),rows.GetDouble(4),
                rows.GetDouble(5),rows.GetInt32(6),rows.GetInt32(7),rows.GetInt32(8),rows.GetBoolean(9)));
        }
        await rows.DisposeAsync();
        var more=items.Count>count;
        if(more)items.RemoveAt(count);
        await tx.CommitAsync(ct);
        return Results.Ok(new { revisionId = id, performanceVersion = WorkerContract.PerformanceVersion, policyVersion=1,ranked,items,firstRank,ownRank,
            next=more?items[^1].AttemptId:(Guid?)null });
    }
}
