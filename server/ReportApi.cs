using System.Text.Json;
using Npgsql;
using static Locus.Server.ModerationAccess;

namespace Locus.Server;

internal static class ReportApi
{
    private sealed record Case(Guid Id,Guid ReporterId,Guid RequestId,string Target,Guid TargetId,
        string Reason,JsonElement Evidence,string State,long Version,bool Appealed,DateTime CreatedAt,DateTime ChangedAt);
    private const string Columns="id,reporter_id,request_id,target,target_id,reason,evidence::text,state,version,appealed,created_at,changed_at";
    private static Case Read(NpgsqlDataReader r)
    {
        using var evidence=JsonDocument.Parse(r.GetString(6));
        return new(r.GetGuid(0),r.GetGuid(1),r.GetGuid(2),r.GetString(3),r.GetGuid(4),r.GetString(5),
            evidence.RootElement.Clone(),r.GetString(7),r.GetInt64(8),r.GetBoolean(9),r.GetDateTime(10),r.GetDateTime(11));
    }
    private static async Task<Case?> OneAsync(NpgsqlCommand q,CancellationToken ct)
    {
        await using var row=await q.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct)?Read(row):null;
    }
    private static async Task<Case?> OwnAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid owner,Guid request,CancellationToken ct)
    {
        await using var q=Command(c,tx,$"SELECT {Columns} FROM player_reports WHERE reporter_id=@owner AND request_id=@request",
            ("owner",owner),("request",request));
        return await OneAsync(q,ct);
    }
    internal static void Map(WebApplication app)
    {
        var reports=app.MapGroup("/api/v1/reports").RequireAuthorization(PlayerAuth.Policy);
        reports.MapGet("",OwnListAsync);
        reports.MapPut("/{id:guid}",SubmitAsync);
        reports.MapGet("/{id:guid}",OwnGetAsync);
        reports.MapPut("/{id:guid}/appeal",AppealAsync);
        var mod=app.MapGroup("/api/v1/moderation").RequireAuthorization(PlayerAuth.Policy);
        mod.MapGet("/reports",QueueAsync);
        mod.MapGet("/reports/{id:guid}",CaseGetAsync);
        mod.MapPut("/reports/{id:guid}",ResolveAsync);
        mod.MapGet("/score-evidence",ScoreQueueAsync);
        mod.MapGet("/score-evidence/{id:guid}",ScoreGetAsync);
    }

    private static async Task<string?> EvidenceAsync(NpgsqlConnection c,NpgsqlTransaction tx,string target,Guid id,CancellationToken ct)
    {
        // Only a currently visible target can be reported by ordinary players.
        // Capture stable identities and hashes, never expose private blob paths.
        var sql=target switch {
            "player"=>"""
                SELECT jsonb_build_object('playerId',p.id,'displayName',p.display_name)::text
                FROM players p WHERE p.id=@id AND p.active
                """,
            "revision"=>$"""
                SELECT jsonb_build_object('revisionId',r.id,'competitionId',r.competition_id,
                    'setId',s.id,'ownerId',s.owner_id,'publicationId',p.id,'gameplaySha256',r.gameplay_sha256,
                    'archiveSha256',p.archive_sha256)::text
                FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id JOIN song_sets s ON s.id=d.set_id
                JOIN map_publications p ON p.id=r.package_publication_id
                WHERE r.id=@id AND r.publication='published' AND s.visibility='published' AND ({MapDelivery.Deliverable})
                """,
            "score"=>$"""
                SELECT jsonb_build_object('attemptId',a.id,'playerId',a.player_id,'revisionId',r.id,
                    'competitionId',r.competition_id,'replaySha256',a.replay_sha256,'gameplaySha256',r.gameplay_sha256)::text
                FROM attempts a JOIN verified_scores v ON v.attempt_id=a.id JOIN players u ON u.id=a.player_id
                JOIN revisions r ON r.id=a.revision_id JOIN difficulties d ON d.id=r.difficulty_id
                JOIN song_sets s ON s.id=d.set_id JOIN map_publications p ON p.id=r.package_publication_id
                WHERE a.id=@id AND a.state='verified' AND v.board_approved AND u.active
                    AND r.publication='published' AND s.visibility='published' AND ({MapDelivery.Deliverable})
                """,
            _=>throw new ArgumentException()
        };
        await using var q=Command(c,tx,sql,("id",id));
        return await q.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<IResult> SubmitAsync(Guid id,HttpContext http,CurrentPlayer actor,NpgsqlDataSource db)
    {
        if(id==Guid.Empty)return Results.BadRequest();
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));var ct=budget.Token;
        var(body,error)=await ModerationApi.BodyAsync(http,ct,"target","targetId","reason");
        if(error!=0)return Results.StatusCode(error);
        string? target,reason;Guid targetId;
        try{
            target=body.GetProperty("target").GetString();reason=body.GetProperty("reason").GetString();
            if(!body.GetProperty("targetId").TryGetGuid(out targetId)||targetId==Guid.Empty)return Results.BadRequest();
        }catch(InvalidOperationException){return Results.BadRequest();}
        if(target is not ("revision" or "player" or "score")||reason is null||!ValidReason(reason))return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        var owner=actor.Value!.Id;
        // Per-reporter transaction lock; no unbounded in-memory counters.
        await using(var gate=Command(c,tx,"SELECT pg_advisory_xact_lock(hashtextextended(@key,12913))",("key",owner.ToString("D"))))
            await gate.ExecuteNonQueryAsync(ct);
        if(!await ActiveAsync(c,tx,actor,ct))return Results.Forbid();
        var prior=await OwnAsync(c,tx,owner,id,ct);
        if(prior is not null)return prior.Target==target&&prior.TargetId==targetId&&prior.Reason==reason?
            Results.Ok(prior):Results.Conflict();
        await using(var quota=Command(c,tx,"""
            SELECT count(*) FROM player_reports WHERE reporter_id=@owner AND created_at>=now()-interval '24 hours'
            """,("owner",owner)))
            if(await quota.ExecuteScalarAsync(ct) is long count&&count>=10)return Results.StatusCode(429);
        var evidence=await EvidenceAsync(c,tx,target,targetId,ct);
        if(evidence is null)return Results.NotFound();
        await using var q=Command(c,tx,$"""
            INSERT INTO player_reports(id,reporter_id,request_id,target,target_id,reason,evidence)
            VALUES(@id,@owner,@request,@target,@targetId,@reason,@evidence::jsonb)
            ON CONFLICT DO NOTHING RETURNING {Columns}
            """,("id",Guid.NewGuid()),("owner",owner),("request",id),("target",target),("targetId",targetId),
            ("reason",reason),("evidence",evidence));
        var result=await OneAsync(q,ct);
        if(result is null)return Results.Conflict();
        await tx.CommitAsync(ct);return Results.Created("/api/v1/reports/"+id.ToString("D"),result);
    }

    private static async Task<IResult> OwnListAsync(Guid? after,int? limit,CurrentPlayer actor,NpgsqlDataSource db,CancellationToken ct)
    {
        var count=limit??50;if(count is <1 or >100||after==Guid.Empty)return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        if(!await ActiveAsync(c,tx,actor,ct))return Results.Forbid();
        await using var q=Command(c,tx,$"""
            SELECT {Columns} FROM player_reports WHERE reporter_id=@owner
                AND (NOT @hasAfter OR request_id>@after) ORDER BY request_id LIMIT @limit
            """,("owner",actor.Value!.Id),("hasAfter",after.HasValue),("after",after??Guid.Empty),("limit",count+1));
        var items=new List<Case>(count+1);
        await using(var rows=await q.ExecuteReaderAsync(ct))while(await rows.ReadAsync(ct))items.Add(Read(rows));
        var more=items.Count>count;if(more)items.RemoveAt(count);
        await tx.CommitAsync(ct);return Results.Ok(new{items,next=more?items[^1].RequestId:(Guid?)null});
    }

    private static async Task<IResult> OwnGetAsync(Guid id,CurrentPlayer actor,NpgsqlDataSource db,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        if(!await ActiveAsync(c,tx,actor,ct))return Results.Forbid();
        var result=await OwnAsync(c,tx,actor.Value!.Id,id,ct);
        await tx.CommitAsync(ct);return result is null?Results.NotFound():Results.Ok(result);
    }

    private static async Task<IResult> CaseGetAsync(Guid id,CurrentPlayer actor,NpgsqlDataSource db,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        if(!await HasAsync(c,tx,actor,[Moderator],ct))return Results.Forbid();
        await using var q=Command(c,tx,$"SELECT {Columns} FROM player_reports WHERE id=@id",("id",id));
        var result=await OneAsync(q,ct);
        await tx.CommitAsync(ct);return result is null?Results.NotFound():Results.Ok(result);
    }

    private static async Task<IResult> QueueAsync(Guid? after,int? limit,CurrentPlayer actor,NpgsqlDataSource db,CancellationToken ct)
    {
        var count=limit??50;if(count is <1 or >100||after==Guid.Empty)return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        if(!await HasAsync(c,tx,actor,[Moderator],ct))return Results.Forbid();
        await using var q=Command(c,tx,$"""
            SELECT {Columns} FROM player_reports WHERE state IN ('open','appealed')
                AND (NOT @hasAfter OR id>@after) ORDER BY id LIMIT @limit
            """,("hasAfter",after.HasValue),("after",after??Guid.Empty),("limit",count+1));
        var items=new List<Case>(count+1);
        await using(var row=await q.ExecuteReaderAsync(ct))
            while(await row.ReadAsync(ct))items.Add(Read(row));
        var more=items.Count>count;if(more)items.RemoveAt(count);
        await tx.CommitAsync(ct);return Results.Ok(new{items,next=more?items[^1].Id:(Guid?)null});
    }

    private static Task<IResult> AppealAsync(Guid id,HttpContext http,CurrentPlayer actor,NpgsqlDataSource db)=>
        ChangeAsync(id,http,actor,db,true);
    private static Task<IResult> ResolveAsync(Guid id,HttpContext http,CurrentPlayer actor,NpgsqlDataSource db)=>
        ChangeAsync(id,http,actor,db,false);
    private static async Task<IResult> ChangeAsync(Guid id,HttpContext http,CurrentPlayer actor,NpgsqlDataSource db,bool appeal)
    {
        if(id==Guid.Empty)return Results.BadRequest();
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));var ct=budget.Token;
        var(body,error)=await ModerationApi.BodyAsync(http,ct,appeal?["expectedVersion","reason"]:["operation","expectedVersion","reason"]);
        if(error!=0)return Results.StatusCode(error);
        string? operation,reason;long version;
        try{
            operation=appeal?"appeal":body.GetProperty("operation").GetString();
            reason=body.GetProperty("reason").GetString();
            if(!body.GetProperty("expectedVersion").TryGetInt64(out version)||version<0||version==long.MaxValue)return Results.BadRequest();
        }catch(InvalidOperationException){return Results.BadRequest();}
        if(operation is not ("appeal" or "resolve" or "dismiss")||(!appeal&&operation=="appeal")||
            reason is null||!ValidReason(reason))return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(c,tx,ct);
        if(appeal?!await ActiveAsync(c,tx,actor,ct):!await HasAsync(c,tx,actor,[Moderator],ct))return Results.Forbid();
        var owner=actor.Value!.Id;
        await using var select=Command(c,tx,$"SELECT {Columns} FROM player_reports WHERE "+(appeal?
            "reporter_id=@owner AND request_id=@id":"id=@id")+" FOR UPDATE",("owner",owner),("id",id));
        var prior=await OneAsync(select,ct);
        if(prior is null)return Results.NotFound();
        if(!appeal&&(prior.ReporterId==owner||
            (prior.Evidence.TryGetProperty("ownerId",out var mapOwner)&&mapOwner.GetGuid()==owner)||
            (prior.Evidence.TryGetProperty("playerId",out var player)&&player.GetGuid()==owner)))return Results.Forbid();
        if(prior.Version!=version||(appeal?(prior.Appealed||prior.State is not ("resolved" or "dismissed")):
            prior.State is not ("open" or "appealed")))return Results.Conflict();
        var next=appeal?"appealed":operation=="resolve"?"resolved":"dismissed";
        await using var update=Command(c,tx,$"""
            UPDATE player_reports SET state=@state,version=version+1,appealed=appealed OR @appeal,changed_at=clock_timestamp()
            WHERE id=@id AND version=@version RETURNING {Columns}
            """,("state",next),("appeal",appeal),("id",prior.Id),("version",version));
        Case? result;
        try{result=await OneAsync(update,ct);}
        catch(PostgresException e) when(e.SqlState==PostgresErrorCodes.UniqueViolation){return Results.Conflict();}
        if(result is null)return Results.Conflict();
        await AuditAsync(c,tx,owner,"report",prior.Id,operation,prior.State,next,reason,ct);
        await tx.CommitAsync(ct);return Results.Ok(result);
    }

    private sealed record ScoreEvidence(Guid AttemptId,Guid PlayerId,Guid RevisionId,string ReplaySha256,
        long ReplayBytes,int RatePercent,int ModFlags,int Perfect,int Good,int Bad,int Miss,int MaxCombo,
        double AccuracyPercent,double Pp,double? MeanErrorMs,double? UnstableRate,int[]? Histogram,
        bool BoardApproved,bool RankApproved,string[] RiskFlags);
    private static ScoreEvidence ReadScore(NpgsqlDataReader r)=>new(r.GetGuid(0),r.GetGuid(1),r.GetGuid(2),
        r.GetString(3),r.GetInt64(4),r.GetInt32(5),r.GetInt32(6),r.GetInt32(7),r.GetInt32(8),r.GetInt32(9),
        r.GetInt32(10),r.GetInt32(11),r.GetDouble(12),r.GetDouble(13),r.IsDBNull(14)?null:r.GetDouble(14),
        r.IsDBNull(15)?null:r.GetDouble(15),r.IsDBNull(16)?null:r.GetFieldValue<int[]>(16),
        r.GetBoolean(17),r.GetBoolean(18),r.GetBoolean(19)?["shared-replay-digest"]:[]);
    private const string ScoreSql="""
        SELECT a.id,a.player_id,a.revision_id,a.replay_sha256,a.replay_bytes,a.rate_percent,a.mod_flags,
            v.perfect,v.good,v.bad,v.miss,v.max_combo,v.accuracy_percent,v.pp,v.mean_error_ms,v.unstable_rate,
            v.histogram,v.board_approved,v.rank_approved,
            EXISTS(SELECT 1 FROM attempts other JOIN revisions ro ON ro.id=other.revision_id
                WHERE other.state='verified' AND other.replay_sha256=a.replay_sha256 AND other.player_id<>a.player_id
                AND ro.gameplay_sha256=r.gameplay_sha256 AND ro.audio_sha256=r.audio_sha256)
        FROM attempts a JOIN effective_verified_scores v ON v.attempt_id=a.id JOIN revisions r ON r.id=a.revision_id
        WHERE a.state='verified' AND a.replay_sha256 IS NOT NULL AND a.replay_bytes IS NOT NULL
        """;
    private static async Task<IResult> ScoreGetAsync(Guid id,CurrentPlayer actor,NpgsqlDataSource db,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        if(!await HasAsync(c,tx,actor,[Moderator,Reviewer],ct))return Results.Forbid();
        await using var q=Command(c,tx,ScoreSql+" AND a.id=@id",("id",id));
        ScoreEvidence? result;
        await using(var row=await q.ExecuteReaderAsync(ct))result=await row.ReadAsync(ct)?ReadScore(row):null;
        await tx.CommitAsync(ct);return result is null?Results.NotFound():Results.Ok(result);
    }
    private static async Task<IResult> ScoreQueueAsync(Guid? after,int? limit,CurrentPlayer actor,NpgsqlDataSource db,CancellationToken ct)
    {
        var count=limit??50;if(count is <1 or >100||after==Guid.Empty)return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        if(!await HasAsync(c,tx,actor,[Moderator,Reviewer],ct))return Results.Forbid();
        await using var q=Command(c,tx,ScoreSql+" AND NOT v.board_approved AND (NOT @hasAfter OR a.id>@after) ORDER BY a.id LIMIT @limit",
            ("hasAfter",after.HasValue),("after",after??Guid.Empty),("limit",count+1));
        var items=new List<ScoreEvidence>(count+1);
        await using(var row=await q.ExecuteReaderAsync(ct))while(await row.ReadAsync(ct))items.Add(ReadScore(row));
        var more=items.Count>count;if(more)items.RemoveAt(count);
        await tx.CommitAsync(ct);return Results.Ok(new{items,next=more?items[^1].AttemptId:(Guid?)null});
    }
}
