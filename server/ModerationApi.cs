using System.Text.Json;
using Npgsql;
using static Locus.Server.ModerationAccess;

namespace Locus.Server;

internal static class ModerationApi
{
    internal static void Map(WebApplication app)
    {
        var group=app.MapGroup("/api/v1/moderation").RequireAuthorization(PlayerAuth.Policy);
        group.MapGet("/capabilities",CapabilitiesAsync);
        group.MapGet("/audit",AuditPageAsync);
        group.MapPut("/players/{id:guid}/capability/{capability}",ChangeCapabilityAsync);
        group.MapPut("/ranking/{target}/{id:guid}",ReviewAsync);
    }

    private static async Task<IResult> CapabilitiesAsync(CurrentPlayer actor,NpgsqlDataSource db,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);
        await using var q=Command(c,null,"""
            SELECT cap.capability FROM players p JOIN player_identities i ON i.player_id=p.id
            LEFT JOIN player_capabilities cap ON cap.player_id=p.id
            WHERE p.id=@id AND p.active AND i.issuer=@issuer AND i.subject=@subject
            ORDER BY cap.capability
            """,("id",actor.Value!.Id),("issuer",actor.Issuer!),("subject",actor.Subject!));
        await using var row=await q.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct))return Results.Forbid();
        var items=new List<string>(3);
        do{if(!row.IsDBNull(0))items.Add(row.GetString(0));}while(await row.ReadAsync(ct));
        return Results.Ok(new {items});
    }

    private sealed record AuditEntry(long Id,Guid? ActorId,string ActorKind,string Target,Guid TargetId,
        string Action,string PreviousState,string NextState,string Reason,DateTime ChangedAt);
    private static async Task<IResult> AuditPageAsync(CurrentPlayer actor,NpgsqlDataSource db,int? limit,long? before,CancellationToken ct)
    {
        var count=limit??50;
        if(count is <1 or >100||before is <=0)return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        if(!await HasAsync(c,tx,actor,All,ct))return Results.Forbid();
        await using var q=Command(c,tx,"""
            SELECT id,actor_id,actor_kind,target,target_id,action,previous_state,next_state,reason,changed_at
            FROM moderation_audit WHERE id<@before OR NOT @hasBefore ORDER BY id DESC LIMIT @limit
            """,("before",before??long.MaxValue),("hasBefore",before.HasValue),("limit",count+1));
        var items=new List<AuditEntry>(count+1);
        await using(var row=await q.ExecuteReaderAsync(ct))
            while(await row.ReadAsync(ct))items.Add(new(row.GetInt64(0),row.IsDBNull(1)?null:row.GetGuid(1),
                row.GetString(2),row.GetString(3),row.GetGuid(4),row.GetString(5),row.GetString(6),
                row.GetString(7),row.GetString(8),row.GetDateTime(9)));
        var more=items.Count>count;
        if(more)items.RemoveAt(count);
        await tx.CommitAsync(ct);
        return Results.Ok(new {items,next=more?items[^1].Id:(long?)null});
    }

    private static async Task<(JsonElement Body,int Error)> BodyAsync(HttpContext http,CancellationToken ct,params string[] shape)
    {
        var error=BinaryIngress.SetBodyLimit(http,2048,"application/json",out _);
        if(error!=0)return (default,error);
        try
        {
            using var doc=await JsonDocument.ParseAsync(http.Request.Body,new JsonDocumentOptions{MaxDepth=4},ct);
            WorkerContract.Shape(doc.RootElement,shape);
            return (doc.RootElement.Clone(),0);
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {return (default,400);}
        catch(BadHttpRequestException e){return (default,e.StatusCode);}
        catch(OperationCanceledException){return (default,408);}
    }

    private static async Task<IResult> ChangeCapabilityAsync(Guid id,string capability,HttpContext http,
        CurrentPlayer actor,NpgsqlDataSource db)
    {
        if(id==Guid.Empty||!ValidCapability(capability))return Results.BadRequest();
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));var ct=budget.Token;
        var (body,error)=await BodyAsync(http,ct,"enabled","expectedEnabled","reason");
        if(error!=0)return Results.StatusCode(error);
        bool enabled,expected;string? reason;
        try{enabled=body.GetProperty("enabled").GetBoolean();expected=body.GetProperty("expectedEnabled").GetBoolean();
            reason=body.GetProperty("reason").GetString();}
        catch(InvalidOperationException){return Results.BadRequest();}
        if(reason is null||!ValidReason(reason))return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(c,tx,ct);
        if(!await HasAsync(c,tx,actor,[Administrator],ct))return Results.Forbid();
        try{await ChangeAsync(c,tx,actor.Value!.Id,id,capability,enabled,expected,reason,ct);}
        catch(Missing){return Results.NotFound();}
        catch(Conflict){return Results.Conflict();}
        await tx.CommitAsync(ct);
        return Results.Ok(new {playerId=id,capability,enabled});
    }

    private static async Task<IResult> ReviewAsync(string target,Guid id,HttpContext http,
        CurrentPlayer actor,NpgsqlDataSource db)
    {
        if(id==Guid.Empty||target is not ("revision" or "score"))return Results.BadRequest();
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));var ct=budget.Token;
        var (body,error)=await BodyAsync(http,ct,"operation","expectedState","reason");
        if(error!=0)return Results.StatusCode(error);
        string? operation,expected,reason;
        try{operation=body.GetProperty("operation").GetString();expected=body.GetProperty("expectedState").GetString();
            reason=body.GetProperty("reason").GetString();}
        catch(InvalidOperationException){return Results.BadRequest();}
        if(operation is null||!RankPolicy.ValidOperation(target,operation)||reason is null||!ValidReason(reason)||
            (target=="revision"?expected is not ("ranked" or "unranked"):expected is not ("private" or "public" or "approved")))
            return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(c,tx,ct);
        string[] required=operation is "unrank" or "revoke"?[Reviewer,Moderator]:[Reviewer];
        if(!await HasAsync(c,tx,actor,required,ct))return Results.Forbid();
        string state;
        try{state=await RankPolicy.ApplyAsync(c,tx,target,id,operation,expected,reason,actor.Value!.Id,ct);}
        catch(RankPolicy.Missing){return Results.NotFound();}
        catch(RankPolicy.Conflict){return Results.Conflict();}
        catch(RankPolicy.SelfReview){return Results.Forbid();}
        await tx.CommitAsync(ct);
        return Results.Ok(new {id,target,state});
    }
}
