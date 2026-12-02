using Npgsql;
using static Locus.Server.ModerationAccess;

namespace Locus.Server;

// Offline trusted operator step for an approved deletion request.
// This is account closure/pseudonymization, NOT proof of complete erasure:
// immutable maps, gameplay history and moderation evidence are retained.
internal static class AccountRetirement
{
    internal static async Task<int> RunAsync(NpgsqlDataSource db,Guid request,CancellationToken ct)
    {
        await using var c=await db.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        // Existing global gate also covers binary admission. Operator must
        // stop all game processes; a connection probe is a defensive check,
        // not a mechanism to prevent a future connection.
        await GlobalRanking.LockAsync(c,tx,ct);
        // A non-superuser cannot see backend_type for another role.
        // Database identity and PID remain visible; conservatively reject
        // every other backend in this database, including maintenance work.
        await using(var peers=Command(c,tx,"""
            SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname=current_database()
                AND pid<>pg_backend_pid())
            """))
            if(await peers.ExecuteScalarAsync(ct) is true)return 1;
        Guid player;
        bool active;
        string name;
        await using(var q=Command(c,tx,"""
            SELECT p.id,p.active,p.display_name FROM privacy_requests r
            JOIN players p ON p.id=r.player_id
            WHERE r.id=@request AND r.kind='deletion' AND r.state='pending'
            FOR UPDATE OF p,r
            """,("request",request)))
        await using(var row=await q.ExecuteReaderAsync(ct))
        {
            if(!await row.ReadAsync(ct))return 1;
            player=row.GetGuid(0);active=row.GetBoolean(1);name=row.GetString(2);
        }
        // Never retire an identity while an interrupted writer or worker
        // still owns a durable claim. Reconcile normally first.
        await using(var busy=Command(c,tx,"""
            SELECT EXISTS(SELECT 1 FROM publication_jobs WHERE owner_id=@player AND state IN ('uploading','running'))
                OR EXISTS(SELECT 1 FROM attempts WHERE player_id=@player AND state IN ('uploading','running'))
            """,("player",player)))
            if(await busy.ExecuteScalarAsync(ct) is true)return 1;

        var pseudonym="Retired_"+player.ToString("N");
        // Longer than any admissible user handle, unique by player ID.
        // Exact retry after an ambiguous command result performs no new
        // mutation/audit. No external subject is emitted in the receipt.
        await using(var linked=Command(c,tx,"""
            SELECT EXISTS(SELECT 1 FROM player_identities WHERE player_id=@player)
                OR EXISTS(SELECT 1 FROM account_invitations WHERE player_id=@player)
            """,("player",player)))
        {
            if(!active&&name==pseudonym&&await linked.ExecuteScalarAsync(ct) is false)
            {
                await tx.CommitAsync(ct);
                WorkerProcess.Write(new{requestId=request,playerId=player,state="retired"});
                return 0;
            }
        }
        var capabilities=new List<string>();
        await using(var q=Command(c,tx,"SELECT capability FROM player_capabilities WHERE player_id=@player ORDER BY capability",
            ("player",player)))
        await using(var rows=await q.ExecuteReaderAsync(ct))
            while(await rows.ReadAsync(ct))capabilities.Add(rows.GetString(0));
        foreach(var capability in capabilities)
            await ChangeAsync(c,tx,null,player,capability,false,true,"Approved offline account retirement",ct);

        await using(var q=Command(c,tx,"""
            UPDATE players SET active=false,display_name=@name,normalized_name=@normalized,
                suspension_reason='Account closed' WHERE id=@player;
            UPDATE attempts SET state=CASE WHEN state='issued' THEN 'abandoned'
                WHEN state='queued' THEN 'rejected' ELSE 'failed' END
                WHERE player_id=@player AND state IN ('issued','queued','retryable');
            UPDATE publication_jobs SET state='rejected',finished_at=clock_timestamp()
                WHERE owner_id=@player AND state IN ('queued','retryable');
            DELETE FROM account_invitations i WHERE i.player_id=@player OR EXISTS(
                SELECT 1 FROM player_identities p WHERE p.player_id=@player
                AND p.issuer=i.issuer AND p.subject=i.subject);
            DELETE FROM player_identities WHERE player_id=@player;
            """,("player",player),("name",pseudonym),("normalized",pseudonym.ToLowerInvariant())))
            await q.ExecuteNonQueryAsync(ct);
        await GlobalRanking.RefreshPlayerLockedAsync(c,tx,player,ct);
        await AuditAsync(c,tx,null,"account",player,"retire",active?"active":"suspended","retired",
            "Approved offline account retirement",ct);
        // Do not mark the deletion request fulfilled here. The operator
        // must still review provider, evidence, content and backups.
        await tx.CommitAsync(ct);
        WorkerProcess.Write(new{requestId=request,playerId=player,state="retired"});
        return 0;
    }
}
