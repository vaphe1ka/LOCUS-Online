using Npgsql;

namespace Locus.Server;

// Shared operator and authorized review policy. No inference
// of cheat-free play from deterministic replay verification.
internal static class RankPolicy
{
    internal static bool PrivateAutoApproval()
    {
        return Environment.GetEnvironmentVariable("LOCUS_PRIVATE_AUTO_RANK") switch
        {
            null or "" or "0" => false,
            "1" => true,
            _ => throw new InvalidOperationException("Invalid private ranking policy setting.")
        };
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection,NpgsqlTransaction tx,
        string sql,params (string Name,object Value)[] parameters)
    {
        var command=new NpgsqlCommand(sql,connection,tx);
        foreach(var (name,value) in parameters)command.Parameters.AddWithValue(name,value);
        return command;
    }

    // Shared eligibility check for explicit approval and the private automatic
    // path. Caller holds ranking lock; lock active player then exact revision.
    // At verification finish the attempt remains running until commit.
    internal static async Task<bool> EligibleAsync(NpgsqlConnection connection,NpgsqlTransaction tx,
        Guid player,Guid revision,CancellationToken ct,bool requireRanked=true)
    {
        await using(var owner=Command(connection,tx,
            "SELECT id FROM players WHERE id=@id AND active FOR SHARE",("id",player)))
            if(await owner.ExecuteScalarAsync(ct) is not Guid)return false;
        await using var map=Command(connection,tx,$"""
            SELECT r.id FROM revisions r JOIN map_publications p ON p.id=r.package_publication_id
            JOIN difficulties d ON d.id=r.difficulty_id JOIN song_sets s ON s.id=d.set_id
            WHERE r.id=@id AND r.publication='published' AND s.visibility='published'
                AND (NOT @requireRanked OR r.ranked)
                AND r.difficulty_version=@difficulty AND ({MapDelivery.Deliverable})
            FOR SHARE OF r,s
            """,("id",revision),("difficulty",WorkerContract.DifficultyVersion),("requireRanked",requireRanked));
        return await map.ExecuteScalarAsync(ct) is Guid;
    }

    internal static bool ValidOperation(string target,string operation) =>
        target=="revision"&&operation is ("rank" or "unrank") ||
        target=="score"&&operation is ("approve" or "publish" or "revoke");

    internal sealed class Conflict : Exception { }
    internal sealed class Missing : Exception { }
    internal sealed class SelfReview : Exception { }

    private sealed record TargetState(string State,Guid Owner,Guid MapOwner);
    private static async Task<TargetState> StateAsync(NpgsqlConnection connection,NpgsqlTransaction tx,
        string target,Guid id,CancellationToken ct)
    {
        await using var q=Command(connection,tx,target=="revision"?"""
            SELECT CASE WHEN r.ranked THEN 'ranked' ELSE 'unranked' END,s.owner_id,s.owner_id
            FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id JOIN song_sets s ON s.id=d.set_id
            WHERE r.id=@id
            """:"""
            SELECT CASE WHEN v.rank_approved THEN 'approved' WHEN v.board_approved THEN 'public' ELSE 'private' END,
                a.player_id,s.owner_id
            FROM verified_scores v JOIN attempts a ON a.id=v.attempt_id
            JOIN revisions r ON r.id=a.revision_id JOIN difficulties d ON d.id=r.difficulty_id
            JOIN song_sets s ON s.id=d.set_id WHERE a.id=@id
            """,("id",id));
        await using var row=await q.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct))throw new Missing();
        return new(row.GetString(0),row.GetGuid(1),row.GetGuid(2));
    }

    // Caller holds ranking lock and has checked actor capability. The exact
    // target state, decision, audit and projection commit together.
    internal static async Task<string> ApplyAsync(NpgsqlConnection connection,NpgsqlTransaction tx,
        string target,Guid id,string operation,string? expected,string reason,Guid? actor,CancellationToken ct)
    {
        if(id==Guid.Empty||!ValidOperation(target,operation)||!ModerationAccess.ValidReason(reason))
            throw new ArgumentException("Invalid ranking operation.");
        var revision=target=="revision";
        var enable=operation is "rank" or "approve" or "publish";
        var boardOnly=operation=="publish";
        var before=await StateAsync(connection,tx,target,id,ct);
        if(expected is not null&&expected!=before.State)throw new Conflict();
        // Positive competitive decisions cannot be self-reviewed. An
        // independent moderator may always remove visibility/eligibility.
        if(enable&&actor.HasValue&&(actor==before.Owner||actor==before.MapOwner))throw new SelfReview();
        bool changed;
        if(revision)
        {
            // Rank only a real, deliverable, current-version package revision.
            // Historical revisions can remain ranked; unrank never deletes data.
            await using var update=Command(connection,tx,$"""
                UPDATE revisions member SET ranked=@enable
                WHERE member.competition_id=(
                    SELECT r.competition_id FROM revisions r WHERE r.id=@id
                      AND (NOT @enable OR (r.publication='published' AND r.difficulty_version=@difficulty
                        AND EXISTS(SELECT 1 FROM map_publications p JOIN song_sets s ON s.id=p.set_id
                            WHERE p.id=r.package_publication_id AND s.visibility='published'
                            AND ({MapDelivery.Deliverable}))))
                ) AND (NOT @enable OR member.publication='published')
                RETURNING member.id
                """,("id",id),("enable",enable),("difficulty",WorkerContract.DifficultyVersion));
            changed=await update.ExecuteScalarAsync(ct) is Guid;
        }
        else
        {
            if(enable)
            {
                Guid owner,map;
                await using(var select=Command(connection,tx,"""
                    SELECT a.player_id,a.revision_id FROM attempts a JOIN verified_scores v ON v.attempt_id=a.id
                    WHERE a.id=@id AND a.state='verified' AND a.issued_at IS NOT NULL
                        AND a.judgement_version=@judgement AND a.difficulty_version=@difficulty
                        AND a.performance_version=@performance AND v.difficulty_version=a.difficulty_version
                        AND v.performance_version=a.performance_version AND v.stars IS NOT NULL
                        AND a.replay_sha256 IS NOT NULL AND a.replay_bytes IS NOT NULL AND (a.mod_flags & 64)=0
                    """,("id",id),("judgement",WorkerContract.JudgementVersion),
                    ("difficulty",WorkerContract.DifficultyVersion),("performance",WorkerContract.PerformanceVersion)))
                {
                    await using var row=await select.ExecuteReaderAsync(ct);
                    if(!await row.ReadAsync(ct))throw new Conflict();
                    owner=row.GetGuid(0);map=row.GetGuid(1);
                }
                if(!await EligibleAsync(connection,tx,owner,map,ct,!boardOnly))
                    throw new Conflict();
            }
            await using var update=Command(connection,tx,
                """
                UPDATE verified_scores SET board_approved=@enable,
                    rank_approved=CASE WHEN @boardOnly THEN rank_approved ELSE @enable END
                WHERE attempt_id=@id RETURNING attempt_id
                """,("id",id),("enable",enable),("boardOnly",boardOnly));
            changed=await update.ExecuteScalarAsync(ct) is Guid;
        }
        if(!changed)throw new Conflict();
        if(revision)await GlobalRanking.RefreshRevisionLockedAsync(connection,tx,id,ct);
        else if(!boardOnly)await GlobalRanking.RefreshScoreLockedAsync(connection,tx,id,ct);
        var after=await StateAsync(connection,tx,target,id,ct);
        await ModerationAccess.AuditAsync(connection,tx,actor,target,id,operation,before.State,after.State,reason,ct);
        return after.State;
    }

    internal static async Task<int> RunAsync(string[] args,CancellationToken ct)
    {
        if(args.Length is not (3 or 4)||!Guid.TryParseExact(args[1],"D",out var id)||id==Guid.Empty||
            !ValidOperation(args[0],args[2]))throw new ArgumentException("Invalid ranking operation.");
        var reason=args.Length==4?args[3]:"Private operator ranking command";
        await using var db=Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        if(!await Database.ReadyAsync(db,ct))throw new InvalidOperationException("Database schema not ready.");
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(connection,tx,ct);
        await ApplyAsync(connection,tx,args[0],id,args[2],null,reason,null,ct);
        await tx.CommitAsync(ct);
        WorkerProcess.Write(new { id, target=args[0], operation=args[2] });
        return 0;
    }
}
