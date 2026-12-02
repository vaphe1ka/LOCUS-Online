using System.Text.Json;
using Npgsql;

namespace Locus.Server;

// Initial closed beta: operators invite an already-created provider
// identity. The desktop redeems after interactive PKCE login, without
// provider admin credentials, reusable invitation secrets or email linking.
internal static class AccountInvitations
{
    internal static void Map(WebApplication app)
    {
        if(!app.Configuration.GetValue<bool>("Registration:InvitesEnabled"))return;
        if(!PlayerAuth.ValidIssuer(app.Configuration["Auth:Issuer"]))
            throw new InvalidOperationException("Invitation redemption requires an HTTPS issuer.");
        app.MapPut("/api/v1/account/register",RedeemAsync).RequireAuthorization("signed-account");
    }

    private static NpgsqlCommand Command(NpgsqlConnection c,NpgsqlTransaction tx,string sql,
        string issuer,string subject)
    {
        var q=new NpgsqlCommand(sql,c,tx);
        q.Parameters.AddWithValue("issuer",issuer);
        q.Parameters.AddWithValue("subject",subject);
        return q;
    }

    private static async Task<IResult> RedeemAsync(HttpContext http,NpgsqlDataSource db,IConfiguration config)
    {
        var identity=PlayerAuth.Identity(http.User);
        if(identity is null||
            (config.GetValue<bool>("Auth:RequireVerifiedEmail")&&!PlayerAuth.VerifiedEmail(http.User)))
            return Results.Forbid();
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        var ct=budget.Token;
        var (body,error)=await ModerationApi.BodyAsync(http,ct,"acceptInvite");
        if(error!=0)return Results.StatusCode(error);
        if(body.GetProperty("acceptInvite").ValueKind!=JsonValueKind.True)return Results.BadRequest();

        var (issuer,subject)=identity.Value;
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        string name;
        Guid? consumed;
        bool eligible;
        // Serialize redemption/revocation/reissue for this exact subject.
        await using(var invite=Command(c,tx,"""
            SELECT display_name,player_id,revoked_at IS NULL AND expires_at>clock_timestamp()
            FROM account_invitations WHERE issuer=@issuer AND subject=@subject FOR UPDATE
            """,issuer,subject))
        await using(var row=await invite.ExecuteReaderAsync(ct))
        {
            if(!await row.ReadAsync(ct))return Results.Forbid();
            name=row.GetString(0);
            consumed=row.IsDBNull(1)?null:row.GetGuid(1);
            eligible=row.GetBoolean(2);
        }
        // A consumed invite never creates a new identity, even after expiry,
        // suspension, or manual unlink. Exact retries return the same profile.
        await using(var existing=Command(c,tx,"""
            SELECT p.id,p.display_name,p.created_at,p.active
            FROM player_identities i JOIN players p ON p.id=i.player_id
            WHERE i.issuer=@issuer AND i.subject=@subject FOR SHARE OF p
            """,issuer,subject))
        await using(var row=await existing.ExecuteReaderAsync(ct))
        {
            if(await row.ReadAsync(ct))
            {
                if(consumed!=row.GetGuid(0)||!row.GetBoolean(3))return Results.Forbid();
                return Results.Ok(new PlayerIdentity(row.GetGuid(0),row.GetString(1),row.GetDateTime(2)));
            }
        }
        if(consumed.HasValue||!eligible||!PlayerProvisioning.ValidName(name))return Results.Forbid();

        var id=Guid.NewGuid();
        DateTime created;
        await using(var player=Command(c,tx,"""
            INSERT INTO players(id,display_name,normalized_name)
            VALUES(@id,@name,@normalized) ON CONFLICT(normalized_name) DO NOTHING RETURNING created_at
            """,issuer,subject))
        {
            player.Parameters.AddWithValue("id",id);
            player.Parameters.AddWithValue("name",name);
            player.Parameters.AddWithValue("normalized",name.ToLowerInvariant());
            if(await player.ExecuteScalarAsync(ct) is not DateTime at)return Results.Conflict();
            created=at;
        }
        // A concurrent trusted legacy provisioning command may win the
        // unique identity. Roll back the new player instead of linking it.
        await using(var bind=Command(c,tx,"""
            INSERT INTO player_identities(issuer,subject,player_id) VALUES(@issuer,@subject,@id)
            ON CONFLICT DO NOTHING
            """,issuer,subject))
        {
            bind.Parameters.AddWithValue("id",id);
            if(await bind.ExecuteNonQueryAsync(ct)!=1)return Results.Conflict();
        }
        await using(var consume=Command(c,tx,"""
            UPDATE account_invitations SET player_id=@id,consumed_at=clock_timestamp()
            WHERE issuer=@issuer AND subject=@subject AND consumed_at IS NULL AND revoked_at IS NULL
                AND expires_at>clock_timestamp()
            """,issuer,subject))
        {
            consume.Parameters.AddWithValue("id",id);
            if(await consume.ExecuteNonQueryAsync(ct)!=1)return Results.Forbid();
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new PlayerIdentity(id,name,created));
    }

    // Local authenticated operator CLI. Issue/reissue only an unconsumed
    // invitation; revoke never unlinks or disables an existing player.
    internal static async Task<int> RunAsync(string[] args,CancellationToken ct)
    {
        if(args.Length<2||args[0] is not ("issue" or "revoke")||
            args.Length!=(args[0]=="issue"?3:2))
            throw new ArgumentException("Usage: invitations issue SUBJECT NAME | revoke SUBJECT");
        var issuer=Environment.GetEnvironmentVariable("Auth__Issuer");
        var subject=args[1];
        if(!PlayerAuth.ValidIssuer(issuer)||!PlayerAuth.ValidSubject(subject))
            throw new ArgumentException("Invalid issuer or subject.");
        await using var db=Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        if(!await Database.ReadyAsync(db,ct))throw new InvalidOperationException("Database schema not ready.");
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        if(args[0]=="revoke")
        {
            await using var revoke=Command(c,tx,"""
                UPDATE account_invitations SET revoked_at=COALESCE(revoked_at,clock_timestamp())
                WHERE issuer=@issuer AND subject=@subject AND consumed_at IS NULL
                """,issuer!,subject);
            if(await revoke.ExecuteNonQueryAsync(ct)!=1)return 1;
            await tx.CommitAsync(ct);
            WorkerProcess.Write(new{state="revoked"});
            return 0;
        }
        var name=args[2];
        if(!PlayerProvisioning.ValidName(name))throw new ArgumentException("Invalid player name.");
        await using var issue=Command(c,tx,"""
            INSERT INTO account_invitations(issuer,subject,display_name,expires_at)
            SELECT @issuer,@subject,@name,now()+interval '7 days'
            WHERE NOT EXISTS(SELECT 1 FROM player_identities WHERE issuer=@issuer AND subject=@subject)
              AND NOT EXISTS(SELECT 1 FROM players WHERE normalized_name=@normalized)
            ON CONFLICT(issuer,subject) DO UPDATE SET display_name=EXCLUDED.display_name,
                issued_at=now(),expires_at=now()+interval '7 days',revoked_at=NULL
            WHERE account_invitations.consumed_at IS NULL
            RETURNING expires_at
            """,issuer!,subject);
        issue.Parameters.AddWithValue("name",name);
        issue.Parameters.AddWithValue("normalized",name.ToLowerInvariant());
        if(await issue.ExecuteScalarAsync(ct) is not DateTime expires)return 1;
        await tx.CommitAsync(ct);
        WorkerProcess.Write(new{state="invited",expiresAt=expires});
        return 0;
    }
}
