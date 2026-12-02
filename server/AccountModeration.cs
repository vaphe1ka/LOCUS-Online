using Npgsql;
using static Locus.Server.ModerationAccess;

namespace Locus.Server;

internal static class AccountModeration
{
    private sealed record State(Guid PlayerId,string DisplayName,bool Active,long Version,string? Reason);
    private const string Columns="id,display_name,active,account_epoch,suspension_reason";
    private static State Read(NpgsqlDataReader r)=>new(r.GetGuid(0),r.GetString(1),r.GetBoolean(2),r.GetInt64(3),
        r.IsDBNull(4)?null:r.GetString(4));
    private static async Task<State?> FindAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid id,bool locked,CancellationToken ct)
    {
        await using var q=Command(c,tx,$"SELECT {Columns} FROM players WHERE id=@id"+(locked?" FOR UPDATE":""),
            ("id",id));
        await using var r=await q.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)?Read(r):null;
    }
    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/account/status",OwnAsync).RequireAuthorization("signed-account");
        // Override the default active-player requirement only for own status.
        // The explicit authenticated-only policy still validates token signature.
        var group=app.MapGroup("/api/v1/moderation/accounts").RequireAuthorization(PlayerAuth.Policy);
        group.MapGet("/suspended",SuspendedAsync);
        group.MapGet("/{id:guid}",GetAsync);
        group.MapPut("/{id:guid}",DecideAsync);
    }

    private static async Task<IResult> OwnAsync(HttpContext http,NpgsqlDataSource db,CancellationToken ct)
    {
        var identity=PlayerAuth.Identity(http.User);
        if(identity is null)return Results.Forbid();
        await using var q=db.CreateCommand("""
            SELECT p.active,p.account_epoch,p.suspension_reason
            FROM players p JOIN player_identities i ON i.player_id=p.id
            WHERE i.issuer=@issuer AND i.subject=@subject
            """);
        q.Parameters.AddWithValue("issuer",identity.Value.Issuer);q.Parameters.AddWithValue("subject",identity.Value.Subject);
        await using var r=await q.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct))return Results.Forbid();
        return Results.Ok(new{active=r.GetBoolean(0),version=r.GetInt64(1),reason=r.IsDBNull(2)?null:r.GetString(2)});
    }
    private static async Task<IResult> SuspendedAsync(Guid? after,int? limit,CurrentPlayer actor,NpgsqlDataSource db,CancellationToken ct)
    {
        var count=limit??50;if(count is <1 or >100||after==Guid.Empty)return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        if(!await HasAsync(c,tx,actor,[Moderator,Administrator],ct))return Results.Forbid();
        await using var q=Command(c,tx,$"""
            SELECT {Columns} FROM players WHERE NOT active AND (NOT @hasAfter OR id>@after)
            ORDER BY id LIMIT @limit
            """,("hasAfter",after.HasValue),("after",after??Guid.Empty),("limit",count+1));
        var items=new List<State>(count+1);
        await using(var rows=await q.ExecuteReaderAsync(ct))while(await rows.ReadAsync(ct))items.Add(Read(rows));
        var more=items.Count>count;if(more)items.RemoveAt(count);
        await tx.CommitAsync(ct);return Results.Ok(new{items,next=more?items[^1].PlayerId:(Guid?)null});
    }
    private static async Task<IResult> GetAsync(Guid id,CurrentPlayer actor,NpgsqlDataSource db,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        if(!await HasAsync(c,tx,actor,[Moderator,Administrator],ct))return Results.Forbid();
        var result=await FindAsync(c,tx,id,false,ct);
        await tx.CommitAsync(ct);return result is null?Results.NotFound():Results.Ok(result);
    }
    private static async Task<IResult> DecideAsync(Guid id,HttpContext http,CurrentPlayer actor,NpgsqlDataSource db)
    {
        if(id==Guid.Empty)return Results.BadRequest();
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));var ct=budget.Token;
        var(body,error)=await ModerationApi.BodyAsync(http,ct,"active","expectedVersion","reason");
        if(error!=0)return Results.StatusCode(error);
        bool active;long expected;string? reason;
        try{
            active=body.GetProperty("active").GetBoolean();reason=body.GetProperty("reason").GetString();
            if(!body.GetProperty("expectedVersion").TryGetInt64(out expected)||expected<0||expected==long.MaxValue)return Results.BadRequest();
        }catch(InvalidOperationException){return Results.BadRequest();}
        if(reason is null||!ValidReason(reason))return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);await using var tx=await c.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(c,tx,ct);
        if(!await HasAsync(c,tx,actor,[Moderator,Administrator],ct)||actor.Value!.Id==id)return Results.Forbid();
        var before=await FindAsync(c,tx,id,true,ct);
        if(before is null)return Results.NotFound();
        if(before.Version!=expected||before.Active==active)return Results.Conflict();
        // An offline retired/unlinked player must not be reactivated by
        // routine moderation. Only trusted identity provisioning may
        // establish a new account binding.
        if(active)
        {
            await using var binding=Command(c,tx,"SELECT EXISTS(SELECT 1 FROM player_identities WHERE player_id=@id)",("id",id));
            if(await binding.ExecuteScalarAsync(ct) is not true)return Results.Conflict();
        }
        var capabilities=new List<string>();
        await using(var q=Command(c,tx,"SELECT capability FROM player_capabilities WHERE player_id=@id ORDER BY capability",("id",id)))
        await using(var rows=await q.ExecuteReaderAsync(ct))
            while(await rows.ReadAsync(ct))capabilities.Add(rows.GetString(0));
        if(capabilities.Count!=0&&!await HasAsync(c,tx,actor,[Administrator],ct))return Results.Forbid();
        // Privileged grants never reappear automatically after reinstatement.
        if(!active)foreach(var capability in capabilities)
            await ChangeAsync(c,tx,actor.Value.Id,id,capability,false,true,"Account suspension",ct);
        await using(var q=Command(c,tx,"""
            UPDATE players SET active=@active,suspension_reason=@reason WHERE id=@id AND account_epoch=@version
            """,("active",active),("id",id),("version",expected)))
        {
            q.Parameters.Add("reason",NpgsqlTypes.NpgsqlDbType.Text).Value=active?DBNull.Value:reason;
            if(await q.ExecuteNonQueryAsync(ct)!=1)return Results.Conflict();
        }
        if(!active)
        {
            // Close work which has no active writer/worker. Do not steal
            // uploading or running claims: their owner closes them normally
            // using the frozen epoch, including after reinstatement.
            await using var retire=Command(c,tx,"""
                UPDATE attempts SET state=CASE WHEN state='queued' THEN 'rejected' ELSE 'failed' END
                WHERE player_id=@id AND state IN ('queued','retryable');
                UPDATE publication_jobs SET state='rejected',finished_at=clock_timestamp()
                WHERE owner_id=@id AND state IN ('queued','retryable');
                """,("id",id));
            await retire.ExecuteNonQueryAsync(ct);
        }
        await AuditAsync(c,tx,actor.Value.Id,"account",id,active?"reinstate":"suspend",
            before.Active?"active":"suspended",active?"active":"suspended",reason,ct);
        await GlobalRanking.RefreshPlayerLockedAsync(c,tx,id,ct);
        var result=await FindAsync(c,tx,id,false,ct)??throw new InvalidOperationException("Missing updated account.");
        await tx.CommitAsync(ct);return Results.Ok(result);
    }
}
