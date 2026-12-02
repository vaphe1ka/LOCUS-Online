using Npgsql;

namespace Locus.Server;

// Public visibility is a read capability, never an attempt issuance capability.
internal static class PublicScoreApi
{
    private const string Route="/api/v1/scores/{id:guid}";
    private sealed record Detail(Guid AttemptId,Guid PlayerId,string DisplayName,Guid RevisionId,
        string GameplaySha256,long AudioDurationMs,int JudgementVersion,int DifficultyVersion,
        int PerformanceVersion,int RatePercent,int ModFlags,long ModSeed,string ReplaySha256,
        long ReplayBytes,int KeyPresses,int Perfect,int Good,int Bad,int Miss,int MaxCombo,
        double AccuracyPercent,double Pp,double Stars,bool RankApproved);

    internal static void Map(WebApplication app,IBlobStore store,MapDelivery.DownloadSlots slots)
    {
        app.MapGet(Route,async (Guid id,NpgsqlDataSource db,CancellationToken ct) =>
        {
            var detail=await FindAsync(db,id,ct);
            return detail is null?Results.NotFound():Results.Ok(detail);
        }).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet(Route+"/replay",(Guid id,HttpContext http,CurrentPlayer player,NpgsqlDataSource db)=>
            DownloadAsync(id,http,player,db,store,slots)).RequireAuthorization(PlayerAuth.Policy);
    }

    private static async Task<Detail?> FindAsync(NpgsqlDataSource db,Guid id,CancellationToken ct)
    {
        await using var command=db.CreateCommand($"""
            SELECT a.id,a.player_id,u.display_name,r.id,r.gameplay_sha256,r.audio_duration_ms,
                a.judgement_version,a.difficulty_version,a.performance_version,
                a.rate_percent,a.mod_flags,a.mod_seed,a.replay_sha256,a.replay_bytes,
                r.key_presses,v.perfect,v.good,v.bad,v.miss,v.max_combo,v.accuracy_percent,v.pp,v.stars,
                (v.rank_approved AND r.ranked)
            FROM attempts a JOIN effective_verified_scores v ON v.attempt_id=a.id
            JOIN players u ON u.id=a.player_id AND u.active
            JOIN revisions r ON r.id=a.revision_id JOIN difficulties d ON d.id=r.difficulty_id
            JOIN song_sets s ON s.id=d.set_id
            JOIN map_publications p ON p.id=r.package_publication_id AND p.set_id=d.set_id
            WHERE a.id=@id AND a.state='verified' AND v.board_approved
              AND r.publication='published' AND s.visibility='published' AND ({MapDelivery.Deliverable})
              AND a.judgement_version=@judgement AND a.difficulty_version=@difficulty
              AND a.performance_version=@performance AND r.difficulty_version=a.difficulty_version
              AND v.difficulty_version=a.difficulty_version AND v.performance_version=a.performance_version
              AND a.replay_bytes BETWEEN 36 AND @maxBytes AND a.replay_key='sha256/'||a.replay_sha256
              AND v.stars IS NOT NULL AND (a.mod_flags & 64)=0
            """);
        command.Parameters.AddWithValue("id",id);
        command.Parameters.AddWithValue("judgement",WorkerContract.JudgementVersion);
        command.Parameters.AddWithValue("difficulty",WorkerContract.DifficultyVersion);
        command.Parameters.AddWithValue("performance",WorkerContract.PerformanceVersion);
        command.Parameters.AddWithValue("maxBytes",ServerAttempts.MaxReplayBytes);
        await using var row=await command.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct))return null;
        return new(row.GetGuid(0),row.GetGuid(1),row.GetString(2),row.GetGuid(3),
            row.GetString(4),row.GetInt64(5),row.GetInt32(6),row.GetInt32(7),row.GetInt32(8),
            row.GetInt32(9),row.GetInt32(10),row.GetInt64(11),row.GetString(12),row.GetInt64(13),
            row.GetInt32(14),row.GetInt32(15),row.GetInt32(16),row.GetInt32(17),row.GetInt32(18),
            row.GetInt32(19),row.GetDouble(20),row.GetDouble(21),row.GetDouble(22),row.GetBoolean(23));
    }

    private static async Task DownloadAsync(Guid id,HttpContext http,CurrentPlayer player,
        NpgsqlDataSource db,IBlobStore store,MapDelivery.DownloadSlots slots)
    {
        if(id==Guid.Empty||http.Request.Headers.ContainsKey("Range"))
        {http.Response.StatusCode=400;return;}
        var owner=player.Value?.Id??throw new InvalidOperationException("Missing authorized player.");
        if(!slots.TryEnter(owner)){http.Response.StatusCode=429;return;}
        try
        {
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            budget.CancelAfter(TimeSpan.FromMinutes(3));
            var ct=budget.Token;
            var detail=await FindAsync(db,id,ct);
            if(detail is null){http.Response.StatusCode=404;return;}
            await using var source=await store.OpenVerifiedAsync(new(detail.ReplayBytes,detail.ReplaySha256),ct);
            if(await FindAsync(db,id,ct)!=detail){http.Response.StatusCode=404;return;}
            await using(var active=db.CreateCommand("SELECT id FROM players WHERE id=@id AND active"))
            {
                active.Parameters.AddWithValue("id",owner);
                if(await active.ExecuteScalarAsync(ct) is not Guid){http.Response.StatusCode=403;return;}
            }
            http.Response.ContentType="application/octet-stream";
            http.Response.ContentLength=detail.ReplayBytes;
            http.Response.Headers["X-Content-SHA256"]=detail.ReplaySha256;
            http.Response.Headers["Content-Disposition"]="attachment; filename=\"score.replay\"";
            http.Response.Headers["X-Content-Type-Options"]="nosniff";
            await source.CopyToAsync(http.Response.Body,65536,ct);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or OperationCanceledException or ArgumentException)
        {
            if(http.Response.HasStarted||http.RequestAborted.IsCancellationRequested)http.Abort();
            else
            {
                http.Response.ContentLength=null;
                http.Response.ContentType=null;
                http.Response.Headers.Remove("X-Content-SHA256");
                http.Response.Headers.Remove("Content-Disposition");
                http.Response.StatusCode=e is OperationCanceledException?408:503;
            }
        }
        finally{slots.Exit(owner);}
    }
}
