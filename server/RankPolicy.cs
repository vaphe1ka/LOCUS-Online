using Npgsql;

namespace Locus.Server;

// Private operator-only policy. No HTTP write surface, and no inference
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

    internal static async Task<int> RunAsync(string[] args,CancellationToken ct)
    {
        if(args.Length!=3||!Guid.TryParseExact(args[1],"D",out var id)||id==Guid.Empty)
            throw new ArgumentException("Usage: ranking revision UUID rank|unrank; ranking score UUID approve|publish|revoke");
        var revision=args[0]=="revision";
        if(!(revision&&args[2] is ("rank" or "unrank"))&&
            !(args[0]=="score"&&args[2] is ("approve" or "publish" or "revoke")))
            throw new ArgumentException("Invalid ranking operation.");
        var enable=args[2] is "rank" or "approve" or "publish";
        var boardOnly=args[2]=="publish";
        await using var db=Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        if(!await Database.ReadyAsync(db,ct))throw new InvalidOperationException("Database schema not ready.");
        await using var connection=await db.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(connection,tx,ct);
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
                        AND EXISTS(SELECT 1 FROM map_publications p WHERE p.id=r.package_publication_id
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
                    if(!await row.ReadAsync(ct))throw new InvalidOperationException("Score is not an eligible verified attempt.");
                    owner=row.GetGuid(0);map=row.GetGuid(1);
                }
                if(!await EligibleAsync(connection,tx,owner,map,ct,!boardOnly))
                    throw new InvalidOperationException("Score owner or revision is not eligible.");
            }
            await using var update=Command(connection,tx,
                """
                UPDATE verified_scores SET board_approved=@enable,
                    rank_approved=CASE WHEN @boardOnly THEN rank_approved ELSE @enable END
                WHERE attempt_id=@id RETURNING attempt_id
                """,("id",id),("enable",enable),("boardOnly",boardOnly));
            changed=await update.ExecuteScalarAsync(ct) is Guid;
        }
        if(!changed)throw new InvalidOperationException("Ranking target not found or ineligible.");
        if(revision)await GlobalRanking.RefreshRevisionLockedAsync(connection,tx,id,ct);
        else if(!boardOnly)await GlobalRanking.RefreshScoreLockedAsync(connection,tx,id,ct);
        await tx.CommitAsync(ct);
        WorkerProcess.Write(new { id, target=args[0], operation=args[2] });
        return 0;
    }
}
