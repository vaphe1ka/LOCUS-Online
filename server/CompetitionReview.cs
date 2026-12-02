using Npgsql;
using static Locus.Server.ModerationAccess;

namespace Locus.Server;

internal static class CompetitionReview
{
    private sealed record State(Guid CompetitionId,Guid RevisionId,Guid OwnerId,Guid SetId,
        string Title,string Difficulty,string Status,long Version);
    private const string Columns="""
        g.competition_id,r.id,s.owner_id,s.id,s.title,r.title,g.status,g.version
        """;
    private const string Joins="""
        FROM competition_reviews g JOIN revisions r ON r.competition_id=g.competition_id
        JOIN difficulties d ON d.id=r.difficulty_id JOIN song_sets s ON s.id=d.set_id
        JOIN map_publications p ON p.id=r.package_publication_id AND p.set_id=s.id
        """;
    private static State Read(NpgsqlDataReader r)=>new(r.GetGuid(0),r.GetGuid(1),r.GetGuid(2),r.GetGuid(3),
        r.GetString(4),r.GetString(5),r.GetString(6),r.GetInt64(7));
    private static async Task<State?> FindAsync(NpgsqlConnection c,NpgsqlTransaction? tx,Guid id,
        bool current,CancellationToken ct)
    {
        await using var q=Command(c,tx,$"""
            SELECT {Columns} {Joins}
            WHERE r.id=@id AND (NOT @current OR r.is_current)
              AND r.publication='published' AND s.visibility='published'
              AND r.difficulty_version=@difficulty AND ({MapDelivery.Deliverable})
            """,("id",id),("current",current),("difficulty",WorkerContract.DifficultyVersion));
        await using var row=await q.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct)?Read(row):null;
    }

    private static async Task<State> UpdateAsync(NpgsqlConnection c,NpgsqlTransaction tx,State before,
        string next,string operation,Guid? actor,string reason,CancellationToken ct)
    {
        await using var q=Command(c,tx,"""
            UPDATE competition_reviews SET status=@status,version=version+1,changed_at=clock_timestamp()
            WHERE competition_id=@id AND version=@version RETURNING version
            """,("status",next),("id",before.CompetitionId),("version",before.Version));
        if(await q.ExecuteScalarAsync(ct) is not long version)throw new RankPolicy.Conflict();
        await AuditAsync(c,tx,actor,"competition",before.CompetitionId,operation,before.Status,next,reason,ct);
        if(before.Status=="ranked"||next=="ranked")
            await GlobalRanking.RefreshRevisionLockedAsync(c,tx,before.RevisionId,ct);
        return before with{Status=next,Version=version};
    }

    internal static async Task<string> OperatorChangeAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid id,
        string operation,string reason,CancellationToken ct)
    {
        var before=await FindAsync(c,tx,id,false,ct)??throw new RankPolicy.Conflict();
        var result=await UpdateAsync(c,tx,before,operation=="rank"?"ranked":"unranked",
            "operator-"+operation,null,reason,ct);
        return result.Status;
    }

    // Publication removal/owner withdrawal use the same canonical state.
    // The existing set/revision writer has already removed visibility/rank.
    internal static async Task ResetSetAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid set,Guid actor,
        string[]? retained,string reason,CancellationToken ct)
    {
        await using var q=Command(c,tx,"""
            WITH prior AS MATERIALIZED (
                SELECT DISTINCT g.competition_id,g.status FROM competition_reviews g
                JOIN revisions r ON r.competition_id=g.competition_id JOIN difficulties d ON d.id=r.difficulty_id
                WHERE d.set_id=@set AND g.status<>'unranked' AND (@all OR NOT(d.authoring_id=ANY(@retained)))
            ), changed AS (
                UPDATE competition_reviews g SET status='unranked',version=version+1,changed_at=clock_timestamp()
                FROM prior WHERE g.competition_id=prior.competition_id RETURNING g.competition_id,prior.status
            )
            INSERT INTO moderation_audit(actor_id,actor_kind,target,target_id,action,previous_state,next_state,reason)
            SELECT @actor,'player','competition',competition_id,'publication-reset',status,'unranked',@reason FROM changed
            """,("set",set),("all",retained is null),("retained",retained??Array.Empty<string>()),
            ("actor",actor),("reason",reason));
        await q.ExecuteNonQueryAsync(ct);
    }

    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/revisions/{id:guid}/competition",GetAsync).RequireAuthorization(PlayerAuth.Policy);
        app.MapPut("/api/v1/revisions/{id:guid}/competition",DecideAsync).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet("/api/v1/moderation/reviews",QueueAsync).RequireAuthorization(PlayerAuth.Policy);
    }
    private static async Task<IResult> GetAsync(Guid id,NpgsqlDataSource db,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);
        var state=await FindAsync(c,null,id,true,ct);
        return state is null?Results.NotFound():Results.Ok(state);
    }

    private static string? Transition(string operation,string status)=>(operation,status) switch
    {
        ("submit","unranked")=>"pending",
        ("withdraw","pending" or "qualified")=>"unranked",
        ("qualify","pending")=>"qualified",
        ("rank","qualified")=>"ranked",
        ("love","pending" or "qualified")=>"loved",
        ("reject","pending" or "qualified")=>"unranked",
        ("unrank","ranked" or "loved" or "qualified")=>"unranked",
        _=>null
    };

    private static async Task<IResult> DecideAsync(Guid id,HttpContext http,CurrentPlayer actor,NpgsqlDataSource db)
    {
        if(id==Guid.Empty)return Results.BadRequest();
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));var ct=budget.Token;
        var(body,error)=await ModerationApi.BodyAsync(http,ct,"operation","expectedVersion","reason");
        if(error!=0)return Results.StatusCode(error);
        string? operation,reason;long expected;
        try{
            operation=body.GetProperty("operation").GetString();reason=body.GetProperty("reason").GetString();
            if(!body.GetProperty("expectedVersion").TryGetInt64(out expected)||expected<0)return Results.BadRequest();
        }catch(InvalidOperationException){return Results.BadRequest();}
        if(operation is not ("submit" or "withdraw" or "qualify" or "rank" or "love" or "reject" or "unrank")||
            reason is null||!ValidReason(reason))return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(c,tx,ct);
        if(!await ActiveAsync(c,tx,actor,ct))return Results.Forbid();
        var before=await FindAsync(c,tx,id,true,ct);
        if(before is null)return Results.NotFound();
        var owner=actor.Value!.Id==before.OwnerId;
        if(operation is "submit" or "withdraw")
        {
            if(!owner)return Results.Forbid();
        }
        else
        {
            var negative=operation is "reject" or "unrank";
            if(!await HasAsync(c,tx,actor,negative?[Reviewer,Moderator]:[Reviewer],ct)||(!negative&&owner))
                return Results.Forbid();
        }
        var next=Transition(operation,before.Status);
        if(expected!=before.Version||next is null)return Results.Conflict();
        var result=await UpdateAsync(c,tx,before,next,operation,actor.Value.Id,reason,ct);
        await tx.CommitAsync(ct);return Results.Ok(result);
    }

    private static async Task<IResult> QueueAsync(CurrentPlayer actor,NpgsqlDataSource db,Guid? after,int? limit,CancellationToken ct)
    {
        var count=limit??50;
        if(count is <1 or >100||after==Guid.Empty)return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        if(!await HasAsync(c,tx,actor,[Reviewer,Moderator],ct))return Results.Forbid();
        await using var q=Command(c,tx,$"""
            SELECT {Columns} {Joins} WHERE r.is_current AND r.publication='published'
            AND s.visibility='published' AND r.difficulty_version=@difficulty AND ({MapDelivery.Deliverable})
            AND g.status IN ('pending','qualified') AND (NOT @hasAfter OR g.competition_id>@after)
            ORDER BY g.competition_id LIMIT @limit
            """,("difficulty",WorkerContract.DifficultyVersion),("hasAfter",after.HasValue),
            ("after",after??Guid.Empty),("limit",count+1));
        var items=new List<State>(count+1);
        await using(var rows=await q.ExecuteReaderAsync(ct))
            while(await rows.ReadAsync(ct))items.Add(Read(rows));
        var more=items.Count>count;if(more)items.RemoveAt(count);
        await tx.CommitAsync(ct);
        return Results.Ok(new{items,next=more?items[^1].CompetitionId:(Guid?)null});
    }
}
