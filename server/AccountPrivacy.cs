using System.Text.Json;
using Npgsql;

namespace Locus.Server;

// Data-subject requests are separate from public reports and moderation.
// Only a linked signed identity or a trusted local operator can see them.
// The workflow tracks requests, never automatically deletes/delivers data.
internal static class AccountPrivacy
{
    private sealed record Receipt(Guid Id,int Version,string State);
    private sealed record Snapshot(Receipt? Export,Receipt? Deletion);
    private sealed record Entry(Guid Id,Guid PlayerId,string Kind,int Version,long Sequence,DateTime CreatedAt);
    private const int PageSize=50;
    private static bool ValidKind(string kind)=>kind is "export" or "deletion";
    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/account/privacy",GetAsync).RequireAuthorization("signed-account");
        app.MapPut("/api/v1/account/privacy/{kind}",RequestAsync).RequireAuthorization("signed-account");
    }

    private static async Task<Guid?> OwnerAsync(NpgsqlConnection c,NpgsqlTransaction tx,HttpContext http,
        bool locked,CancellationToken ct)
    {
        var identity=PlayerAuth.Identity(http.User);
        if(identity is null)return null;
        // Inactive users retain privacy rights. Bindings are immutable to
        // HTTP; the trusted unlink/erasure procedure must lock the parent
        // exclusively before changing a binding, or run offline.
        await using var q=new NpgsqlCommand("""
            SELECT p.id FROM player_identities i JOIN players p ON p.id=i.player_id
            WHERE i.issuer=@issuer AND i.subject=@subject
            """+(locked?" FOR UPDATE OF p":""),c,tx);
        q.Parameters.AddWithValue("issuer",identity.Value.Issuer);
        q.Parameters.AddWithValue("subject",identity.Value.Subject);
        var owner=await q.ExecuteScalarAsync(ct) as Guid?;
        if(!locked||owner is null)return owner;
        // A fresh statement after waiting for the owner lock sees any
        // trusted identity unlink that completed before we acquired it.
        await using var check=new NpgsqlCommand("""
            SELECT player_id FROM player_identities
            WHERE issuer=@issuer AND subject=@subject AND player_id=@owner
            """,c,tx);
        check.Parameters.AddWithValue("issuer",identity.Value.Issuer);
        check.Parameters.AddWithValue("subject",identity.Value.Subject);
        check.Parameters.AddWithValue("owner",owner.Value);
        return await check.ExecuteScalarAsync(ct) as Guid?;
    }

    private static async Task<Snapshot> ReadAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid owner,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT DISTINCT ON(kind) kind,id,version,state FROM privacy_requests
            WHERE player_id=@owner ORDER BY kind,version DESC
            """,c,tx);
        q.Parameters.AddWithValue("owner",owner);
        Receipt? export=null,deletion=null;
        await using var rows=await q.ExecuteReaderAsync(ct);
        while(await rows.ReadAsync(ct))
        {
            var receipt=new Receipt(rows.GetGuid(1),rows.GetInt32(2),rows.GetString(3));
            if(rows.GetString(0)=="export")export=receipt;else deletion=receipt;
        }
        return new(export,deletion);
    }

    private static async Task<IResult> GetAsync(HttpContext http,NpgsqlDataSource db,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        var owner=await OwnerAsync(c,tx,http,false,ct);
        if(owner is null)return Results.Forbid();
        var result=await ReadAsync(c,tx,owner.Value,ct);
        await tx.CommitAsync(ct);
        return Results.Ok(result);
    }

    private static async Task<IResult> RequestAsync(string kind,HttpContext http,NpgsqlDataSource db)
    {
        if(!ValidKind(kind))return Results.BadRequest();
        if(PlayerAuth.Identity(http.User) is null)return Results.Forbid();
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(15));var ct=budget.Token;
        var(body,error)=await ModerationApi.BodyAsync(http,ct,"expectedVersion","confirm");
        if(error!=0)return Results.StatusCode(error);
        var version=body.GetProperty("expectedVersion");
        if(body.GetProperty("confirm").ValueKind!=JsonValueKind.True||version.ValueKind!=JsonValueKind.Number||
            !version.TryGetInt32(out var expected)||expected<0||expected>=int.MaxValue-1)
            return Results.BadRequest();
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        var owner=await OwnerAsync(c,tx,http,true,ct);
        if(owner is null)return Results.Forbid();
        // The owner row is already locked. Operator completion uses the
        // same lock order, so HTTP needs no UPDATE grant on privacy receipts.
        // No attempt to create another pending request on a lost response.
        int latest=0;string? state=null;bool cooldown=false;
        await using(var q=new NpgsqlCommand("""
            SELECT version,state,resolved_at>clock_timestamp()-interval '24 hours'
            FROM privacy_requests WHERE player_id=@owner AND kind=@kind ORDER BY version DESC LIMIT 1
            """,c,tx))
        {
            q.Parameters.AddWithValue("owner",owner.Value);q.Parameters.AddWithValue("kind",kind);
            await using var row=await q.ExecuteReaderAsync(ct);
            if(await row.ReadAsync(ct))
            {
                latest=row.GetInt32(0);state=row.GetString(1);
                cooldown=!row.IsDBNull(2)&&row.GetBoolean(2);
            }
        }
        if(state=="pending")
        {
            if(expected!=latest&&expected!=latest-1)return Results.Conflict();
            var existing=await ReadAsync(c,tx,owner.Value,ct);
            await tx.CommitAsync(ct);
            return Results.Ok(existing);
        }
        if(expected!=latest)return Results.Conflict();
        if(cooldown)return Results.StatusCode(429);
        await using(var q=new NpgsqlCommand("""
            INSERT INTO privacy_requests(id,player_id,kind,version) VALUES(@id,@owner,@kind,@version)
            """,c,tx))
        {
            q.Parameters.AddWithValue("id",Guid.NewGuid());q.Parameters.AddWithValue("owner",owner.Value);
            q.Parameters.AddWithValue("kind",kind);q.Parameters.AddWithValue("version",latest+1);
            await q.ExecuteNonQueryAsync(ct);
        }
        var result=await ReadAsync(c,tx,owner.Value,ct);
        await tx.CommitAsync(ct);
        return Results.Ok(result);
    }

    internal static async Task<int> RunAsync(string[] args,CancellationToken ct)
    {
        if(args.Length==0)throw new ArgumentException("Usage: privacy list [AFTER] | export ID PATH | retire ID --offline --provider-disabled | resolve ID fulfilled|declined");
        await using var db=Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        if(!await Database.ReadyAsync(db,ct))throw new InvalidOperationException("Database schema not ready.");
        if(args is ["export",var request, var destination]&&Guid.TryParseExact(request,"D",out var exportId))
            return await PrivacyExport.WriteAsync(db,exportId,destination,ct);
        if(args is ["retire",var retire,"--offline","--provider-disabled"]&&
            Guid.TryParseExact(retire,"D",out var retireId)&&retireId!=Guid.Empty)
            return await AccountRetirement.RunAsync(db,retireId,ct);
        if(args[0]=="list"&&args.Length<=2)
        {
            long after=0;
            if(args.Length==2&&(!long.TryParse(args[1],out after)||after<0))throw new ArgumentException("Invalid cursor.");
            await using var q=db.CreateCommand("""
                SELECT id,player_id,kind,version,sequence,created_at FROM privacy_requests
                WHERE state='pending' AND sequence>@after ORDER BY sequence LIMIT @limit
                """);
            q.Parameters.AddWithValue("after",after);q.Parameters.AddWithValue("limit",PageSize+1);
            var items=new List<Entry>(PageSize+1);
            await using(var rows=await q.ExecuteReaderAsync(ct))
                while(await rows.ReadAsync(ct))
                    items.Add(new(rows.GetGuid(0),rows.GetGuid(1),rows.GetString(2),rows.GetInt32(3),rows.GetInt64(4),rows.GetDateTime(5)));
            var more=items.Count>PageSize;
            if(more)items.RemoveAt(PageSize);
            WorkerProcess.Write(new{items,next=more?(long?)items[^1].Sequence:null});
            return 0;
        }
        if(args is ["resolve",var raw,var state]&&Guid.TryParseExact(raw,"D",out var id)&&id!=Guid.Empty&&
            state is "fulfilled" or "declined")
        {
            // Terminal state is a local operator attestation that the
            // separately verified/delivered data-subject process finished.
            await using var c=await db.OpenConnectionAsync(ct);
            await using var tx=await c.BeginTransactionAsync(ct);
            // Serialize with the signed-account request before reading or
            // updating the receipt. The owner is immutable in this workflow.
            await using(var owner=new NpgsqlCommand("""
                SELECT p.id FROM players p JOIN privacy_requests r ON r.player_id=p.id
                WHERE r.id=@id FOR UPDATE OF p
                """,c,tx))
            {
                owner.Parameters.AddWithValue("id",id);
                if(await owner.ExecuteScalarAsync(ct) is not Guid)return 1;
            }
            await using var q=new NpgsqlCommand("""
                UPDATE privacy_requests SET state=@state,resolved_at=clock_timestamp()
                WHERE id=@id AND state='pending' RETURNING version
                """,c,tx);
            q.Parameters.AddWithValue("state",state);q.Parameters.AddWithValue("id",id);
            if(await q.ExecuteScalarAsync(ct) is not int version)return 1;
            await tx.CommitAsync(ct);
            WorkerProcess.Write(new{id,version,state});
            return 0;
        }
        throw new ArgumentException("Usage: privacy list [AFTER] | export ID PATH | retire ID --offline --provider-disabled | resolve ID fulfilled|declined");
    }
}
