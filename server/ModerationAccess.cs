using System.Text;
using Npgsql;

namespace Locus.Server;

internal static class ModerationAccess
{
    internal const string Administrator="administrator";
    internal const string Moderator="moderator";
    internal const string Reviewer="ranking-reviewer";
    internal static readonly string[] All=[Administrator,Moderator,Reviewer];
    internal static bool ValidCapability(string capability)=>All.Contains(capability,StringComparer.Ordinal);
    internal static bool ValidReason(string reason)=>reason.Length is >=1 and <=256&&
        reason==reason.Trim()&&!reason.Any(char.IsControl)&&Encoding.UTF8.GetByteCount(reason)<=1024;

    internal static NpgsqlCommand Command(NpgsqlConnection c,NpgsqlTransaction? tx,string sql,
        params (string Name,object Value)[] parameters)
    {
        var q=new NpgsqlCommand(sql,c,tx);
        foreach(var (name,value) in parameters)q.Parameters.AddWithValue(name,value);
        return q;
    }

    // Parent-row lock precedes a fresh statement checking identity/capability.
    // Grant/revoke and account disable lock the same player exclusively.
    // The second statement sees a revocation that committed while waiting.
    // Identity bindings themselves are immutable to the HTTP runtime.
    private static async Task<bool> LockActiveAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        CurrentPlayer actor,CancellationToken ct)
    {
        if(actor.Value is null||actor.Issuer is null||actor.Subject is null)return false;
        await using var q=Command(c,tx,"SELECT id FROM players WHERE id=@id AND active FOR SHARE",
            ("id",actor.Value.Id));
        return await q.ExecuteScalarAsync(ct) is Guid;
    }

    internal static async Task<bool> ActiveAsync(NpgsqlConnection c,NpgsqlTransaction tx,CurrentPlayer actor,CancellationToken ct)
    {
        if(!await LockActiveAsync(c,tx,actor,ct))return false;
        await using var q=Command(c,tx,"""
            SELECT player_id FROM player_identities
            WHERE player_id=@id AND issuer=@issuer AND subject=@subject
            """,("id",actor.Value!.Id),("issuer",actor.Issuer!),("subject",actor.Subject!));
        return await q.ExecuteScalarAsync(ct) is Guid;
    }

    // Revalidate exact issuer/subject and capability after locking the owner.
    internal static async Task<bool> HasAsync(NpgsqlConnection c,NpgsqlTransaction tx,CurrentPlayer actor,
        string[] roles,CancellationToken ct)
    {
        if(!await LockActiveAsync(c,tx,actor,ct))return false;
        await using var q=Command(c,tx,"""
            SELECT cap.capability FROM player_identities i JOIN player_capabilities cap ON cap.player_id=i.player_id
            WHERE i.player_id=@id AND i.issuer=@issuer AND i.subject=@subject AND cap.capability=ANY(@roles)
            ORDER BY cap.capability LIMIT 1
            """,("id",actor.Value!.Id),("issuer",actor.Issuer!),("subject",actor.Subject!),("roles",roles));
        return await q.ExecuteScalarAsync(ct) is string;
    }

    internal static async Task AuditAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid? actor,
        string target,Guid targetId,string action,string before,string after,string reason,CancellationToken ct)
    {
        if(!ValidReason(reason))throw new ArgumentException("Invalid audit reason.");
        await using var q=Command(c,tx,"""
            INSERT INTO moderation_audit(actor_id,actor_kind,target,target_id,action,previous_state,next_state,reason)
            VALUES (@actor,@kind,@target,@id,@action,@before,@after,@reason)
            """,("kind",actor.HasValue?"player":"operator"),("target",target),("id",targetId),
            ("action",action),("before",before),("after",after),("reason",reason));
        q.Parameters.Add("actor",NpgsqlTypes.NpgsqlDbType.Uuid).Value=(object?)actor??DBNull.Value;
        await q.ExecuteNonQueryAsync(ct);
    }

    internal sealed class Conflict : Exception { }
    internal sealed class Missing : Exception { }

    // Caller holds the ranking lock, including role grants/revocations.
    internal static async Task ChangeAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid? actor,
        Guid target,string capability,bool enabled,bool? expected,string reason,CancellationToken ct)
    {
        if(target==Guid.Empty||!ValidCapability(capability)||!ValidReason(reason))throw new ArgumentException("Invalid capability decision.");
        await using(var account=Command(c,tx,"SELECT active FROM players WHERE id=@id FOR UPDATE",("id",target)))
        {
            if(await account.ExecuteScalarAsync(ct) is not bool active)throw new Missing();
            if(enabled&&!active)throw new Conflict();
        }
        bool before;
        await using(var prior=Command(c,tx,"SELECT EXISTS(SELECT 1 FROM player_capabilities WHERE player_id=@id AND capability=@role)",
            ("id",target),("role",capability)))before=await prior.ExecuteScalarAsync(ct) is true;
        if(expected.HasValue&&expected.Value!=before)throw new Conflict();
        await using(var write=Command(c,tx,enabled?"""
            INSERT INTO player_capabilities(player_id,capability) VALUES (@id,@role) ON CONFLICT DO NOTHING
            """:"DELETE FROM player_capabilities WHERE player_id=@id AND capability=@role",("id",target),("role",capability)))
            await write.ExecuteNonQueryAsync(ct);
        await AuditAsync(c,tx,actor,"capability",target,(enabled?"grant:":"revoke:")+capability,
            before?"enabled":"disabled",enabled?"enabled":"disabled",reason,ct);
    }

    internal static async Task<int> RunAsync(string[] args,CancellationToken ct)
    {
        if(args.Length!=4||args[0] is not ("grant" or "revoke")||
            !Guid.TryParseExact(args[1],"D",out var id))throw new ArgumentException("Invalid moderation command.");
        await using var db=Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        if(!await Database.ReadyAsync(db,ct))throw new InvalidOperationException("Database schema not ready.");
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(c,tx,ct);
        var enabled=args[0]=="grant";
        await ChangeAsync(c,tx,null,id,args[2],enabled,null,args[3],ct);
        await tx.CommitAsync(ct);
        WorkerProcess.Write(new {playerId=id,capability=args[2],enabled});
        return 0;
    }
}
