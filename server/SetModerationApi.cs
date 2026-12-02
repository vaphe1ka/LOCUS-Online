using Npgsql;
using static Locus.Server.ModerationAccess;

namespace Locus.Server;

internal static class SetModerationApi
{
    private sealed record State(Guid SetId,Guid PublicationId,Guid OwnerId,string Title,
        string Visibility,string? HeldFrom,long VisibilityVersion);
    // One current publication must remain identifiable even while withdrawn.
    private const string Columns="s.id,b.publication_id,s.owner_id,s.title,s.visibility,s.held_from,s.visibility_version";
    private const string Basis="""
        FROM song_sets s
        JOIN LATERAL (
            SELECT DISTINCT r.package_publication_id AS publication_id
            FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
            WHERE d.set_id=s.id AND (r.is_current OR r.current_before_withdrawal)
        ) b ON true
        """;
    private static State Read(NpgsqlDataReader row)=>new(row.GetGuid(0),row.GetGuid(1),row.GetGuid(2),row.GetString(3),
        row.GetString(4),row.IsDBNull(5)?null:row.GetString(5),row.GetInt64(6));

    private static async Task<State?> FindAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid id,CancellationToken ct)
    {
        await using var q=Command(c,tx,$"SELECT {Columns} {Basis} WHERE s.id=@id",("id",id));
        await using var row=await q.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct)||row.IsDBNull(1))return null;
        var state=Read(row);
        if(await row.ReadAsync(ct))throw new InvalidOperationException("Ambiguous current publication.");
        return state;
    }

    internal static void Map(WebApplication app)
    {
        var group=app.MapGroup("/api/v1/moderation/sets").RequireAuthorization(PlayerAuth.Policy);
        group.MapGet("/{id:guid}",GetAsync);
        group.MapGet("/held",HeldAsync);
        group.MapPut("/{id:guid}",DecideAsync);
    }

    private static async Task<IResult> GetAsync(Guid id,CurrentPlayer actor,NpgsqlDataSource db,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        if(!await HasAsync(c,tx,actor,[Moderator],ct))return Results.Forbid();
        var state=await FindAsync(c,tx,id,ct);
        await tx.CommitAsync(ct);
        return state is null?Results.NotFound():Results.Ok(state);
    }

    private static async Task<IResult> HeldAsync(Guid? after,int? limit,CurrentPlayer actor,NpgsqlDataSource db,CancellationToken ct)
    {
        var count=limit??50;
        if(count is <1 or >100||after==Guid.Empty)return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        if(!await HasAsync(c,tx,actor,[Moderator],ct))return Results.Forbid();
        await using var q=Command(c,tx,$"""
            SELECT {Columns} {Basis} WHERE s.visibility='held' AND b.publication_id IS NOT NULL
            AND (NOT @hasAfter OR s.id>@after) ORDER BY s.id LIMIT @limit
            """,("hasAfter",after.HasValue),("after",after??Guid.Empty),("limit",count+1));
        var items=new List<State>(count+1);
        await using(var rows=await q.ExecuteReaderAsync(ct))
            while(await rows.ReadAsync(ct))items.Add(Read(rows));
        var more=items.Count>count;if(more)items.RemoveAt(count);
        await tx.CommitAsync(ct);
        return Results.Ok(new{items,next=more?items[^1].SetId:(Guid?)null});
    }

    private static async Task<IResult> DecideAsync(Guid id,HttpContext http,CurrentPlayer actor,NpgsqlDataSource db)
    {
        if(id==Guid.Empty)return Results.BadRequest();
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));var ct=budget.Token;
        var(body,error)=await ModerationApi.BodyAsync(http,ct,"operation","publicationId","expectedVersion","reason");
        if(error!=0)return Results.StatusCode(error);
        string? operation,reason;Guid publication;long expected;
        try
        {
            operation=body.GetProperty("operation").GetString();reason=body.GetProperty("reason").GetString();
            if(!body.GetProperty("publicationId").TryGetGuid(out publication)||publication==Guid.Empty||
               !body.GetProperty("expectedVersion").TryGetInt64(out expected)||expected<0||expected==long.MaxValue)
                return Results.BadRequest();
        }catch(InvalidOperationException){return Results.BadRequest();}
        if(operation is not ("hold" or "release")||reason is null||!ValidReason(reason))return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(c,tx,ct);
        if(!await HasAsync(c,tx,actor,[Moderator],ct))return Results.Forbid();
        // All visibility/publication writers hold the same ranking lock.
        var before=await FindAsync(c,tx,id,ct);
        if(before is null)return Results.NotFound();
        if(before.VisibilityVersion!=expected||before.PublicationId!=publication)return Results.Conflict();
        var hold=operation=="hold";
        if(hold?before.Visibility=="held":before.Visibility!="held"||before.HeldFrom is null)return Results.Conflict();
        if(!hold&&actor.Value!.Id==before.OwnerId)return Results.Forbid();
        var next=hold?"held":before.HeldFrom!;
        var heldFrom=hold?before.Visibility:null;
        if(hold&&before.Visibility=="published")
            await SetVisibilityApi.ChangeMembersAsync(c,tx,id,true,ct);
        if(!hold&&next=="published")
            await SetVisibilityApi.ChangeMembersAsync(c,tx,id,false,ct);
        await using(var q=Command(c,tx,"""
            UPDATE song_sets SET visibility=@next,held_from=@from,visibility_version=visibility_version+1
            WHERE id=@id AND visibility_version=@expected RETURNING visibility_version
            """,("next",next),("from",(object?)heldFrom??DBNull.Value),("id",id),("expected",expected)))
        {
            q.Parameters["from"].NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Text;
            if(await q.ExecuteScalarAsync(ct) is not long version||version!=expected+1)
                throw new InvalidOperationException("Visibility version changed.");
        }
        var moderator=actor.Value!.Id;
        await using(var audit=Command(c,tx,"""
            INSERT INTO set_visibility_audit(set_id,version,actor_id,publication_id,previous_state,next_state,reason)
            VALUES (@set,@version,@actor,@publication,@old,@next,@reason)
            """,("set",id),("version",expected+1),("actor",moderator),("publication",publication),
            ("old",before.Visibility),("next",next),("reason",hold?"moderator_hold":"moderator_release")))
            await audit.ExecuteNonQueryAsync(ct);
        await AuditAsync(c,tx,moderator,"set",id,operation,before.Visibility,next,reason,ct);
        if(hold)await CompetitionReview.ResetSetAsync(c,tx,id,moderator,null,"Moderation hold",ct);
        await GlobalRanking.RefreshSetLockedAsync(c,tx,id,ct);
        await tx.CommitAsync(ct);
        return Results.Ok(before with{Visibility=next,HeldFrom=heldFrom,VisibilityVersion=expected+1});
    }
}
