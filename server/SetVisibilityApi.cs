using System.Text.Json;
using Npgsql;

namespace Locus.Server;

internal static class SetVisibilityApi
{
    internal static async Task<IResult> ChangeAsync(Guid id, HttpContext http, CurrentPlayer player, NpgsqlDataSource db)
    {
        if(id==Guid.Empty)return Results.BadRequest();
        var error=BinaryIngress.SetBodyLimit(http,1024,"application/json",out _);
        if(error!=0)return Results.StatusCode(error);
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        var ct=budget.Token;
        Guid publication;
        long version;
        string? desired;
        try
        {
            using var doc=await JsonDocument.ParseAsync(http.Request.Body,new JsonDocumentOptions { MaxDepth=4 },ct);
            var root=doc.RootElement;
            WorkerContract.Shape(root,"publicationId","visibilityVersion","visibility");
            if(!root.GetProperty("publicationId").TryGetGuid(out publication)||publication==Guid.Empty||
               !root.GetProperty("visibilityVersion").TryGetInt64(out version)||version<0||version==long.MaxValue)
                return Results.BadRequest();
            desired=root.GetProperty("visibility").GetString();
            if(desired is not ("published" or "withdrawn"))return Results.BadRequest();
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {return Results.BadRequest();}
        catch(BadHttpRequestException e){return Results.StatusCode(e.StatusCode);}
        catch(OperationCanceledException){return Results.StatusCode(408);}
        var owner=player.Value?.Id??throw new InvalidOperationException("Missing authorized player.");
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(connection,tx,ct);
        NpgsqlCommand Command(string sql,params (string Name,object Value)[] parameters)
        {
            var command=new NpgsqlCommand(sql,connection,tx);
            foreach(var (name,value) in parameters)command.Parameters.AddWithValue(name,value);
            return command;
        }
        await using(var active=Command("SELECT id FROM players WHERE id=@owner AND active FOR SHARE",("owner",owner)))
            if(await active.ExecuteScalarAsync(ct) is not Guid)return Results.Forbid();
        string state;
        long actual;
        await using(var target=Command("""
            SELECT visibility,visibility_version FROM song_sets
            WHERE id=@set AND owner_id=@owner FOR UPDATE
            """,("set",id),("owner",owner)))
        await using(var rows=await target.ExecuteReaderAsync(ct))
        {
            if(!await rows.ReadAsync(ct))return Results.NotFound();
            state=rows.GetString(0);actual=rows.GetInt64(1);
        }
        if(state=="held")return Results.Conflict();
        await using(var basis=Command("""
            SELECT DISTINCT r.package_publication_id FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
            WHERE d.set_id=@set AND (r.is_current OR r.current_before_withdrawal)
            """,("set",id)))
        await using(var rows=await basis.ExecuteReaderAsync(ct))
        {
            if(!await rows.ReadAsync(ct)||rows.IsDBNull(0)||rows.GetGuid(0)!=publication||await rows.ReadAsync(ct))
                return Results.Conflict();
        }
        if(state==desired&&(actual==version||actual==version+1))
        {
            await tx.CommitAsync(ct);
            return Results.Ok(new {setId=id,publicationId=publication,visibility=state,visibilityVersion=actual});
        }
        if(actual!=version||state==desired)return Results.Conflict();
        var withdraw=desired=="withdrawn";
        await ChangeMembersAsync(connection,tx,id,withdraw,ct);
        await using(var update=Command("""
            UPDATE song_sets SET visibility=@desired,visibility_version=visibility_version+1 WHERE id=@set
            """,("desired",desired),("set",id)))
            await update.ExecuteNonQueryAsync(ct);
        await using(var audit=Command("""
            INSERT INTO set_visibility_audit(set_id,version,actor_id,publication_id,previous_state,next_state,reason)
            VALUES (@set,@version,@owner,@publication,@old,@desired,'owner_request')
            """,("set",id),("version",actual+1),("owner",owner),("publication",publication),
            ("old",state),("desired",desired)))
            await audit.ExecuteNonQueryAsync(ct);
        if(withdraw)await CompetitionReview.ResetSetAsync(connection,tx,id,owner,null,"Owner withdrew set",ct);
        await GlobalRanking.RefreshSetLockedAsync(connection,tx,id,ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new {setId=id,publicationId=publication,visibility=desired,visibilityVersion=actual+1});
    }

    internal static async Task ChangeMembersAsync(NpgsqlConnection connection,NpgsqlTransaction tx,
        Guid id,bool withdraw,CancellationToken ct)
    {
        await using var update=ModerationAccess.Command(connection,tx,withdraw?"""
            UPDATE revisions r SET publication='withdrawn',ranked=false,is_current=false,
                withdrawn_by_set=true,current_before_withdrawal=r.is_current
            FROM difficulties d WHERE d.id=r.difficulty_id AND d.set_id=@set AND r.publication='published'
            """:"""
            UPDATE revisions r SET publication='published',ranked=false,is_current=r.current_before_withdrawal,
                withdrawn_by_set=false,current_before_withdrawal=false
            FROM difficulties d WHERE d.id=r.difficulty_id AND d.set_id=@set AND r.withdrawn_by_set
            """,("set",id));
        if(await update.ExecuteNonQueryAsync(ct)==0)throw new InvalidOperationException("Missing visibility members.");
    }
}
