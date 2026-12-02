using Npgsql;

namespace Locus.Server;

// Offline operator workflow. One bounded replay per invocation, durable
// generation progress, no ranking lock held while a container runs.
internal static class ScoreRecalculation
{
    private const string Eligible = """
        a.state='verified' AND a.judgement_version=@judgement
        AND a.difficulty_version=@difficulty AND a.performance_version=@performance
        AND v.difficulty_version=a.difficulty_version AND v.performance_version=a.performance_version
        """;

    private static NpgsqlCommand Command(NpgsqlConnection connection,NpgsqlTransaction? tx,string sql,Guid id)
    {
        var command=new NpgsqlCommand(sql,connection,tx);
        command.Parameters.AddWithValue("id",id);
        command.Parameters.AddWithValue("judgement",WorkerContract.JudgementVersion);
        command.Parameters.AddWithValue("difficulty",WorkerContract.DifficultyVersion);
        command.Parameters.AddWithValue("performance",WorkerContract.PerformanceVersion);
        return command;
    }

    private static async Task<bool> IsSealedAsync(NpgsqlConnection c,NpgsqlTransaction? tx,Guid id,CancellationToken ct)
    {
        await using var q=Command(c,tx,"""
            SELECT sealed_at IS NOT NULL FROM score_recalculation_generations
            WHERE id=@id AND judgement_version=@judgement
                AND difficulty_version=@difficulty AND performance_version=@performance
            """,id);
        return await q.ExecuteScalarAsync(ct) as bool?
            ?? throw new InvalidOperationException("Unknown or incompatible generation.");
    }
    private static async Task<Guid?> NextAsync(NpgsqlConnection c,NpgsqlTransaction? tx,Guid id,CancellationToken ct)
    {
        await using var q=Command(c,tx,$"""
            SELECT a.id FROM attempts a JOIN verified_scores v ON v.attempt_id=a.id
            WHERE ({Eligible}) AND NOT EXISTS (
                SELECT 1 FROM score_recalculation_values x WHERE x.generation_id=@id AND x.attempt_id=a.id)
            ORDER BY a.id LIMIT 1
            """,id);
        return await q.ExecuteScalarAsync(ct) as Guid?;
    }

    private static async Task RunOneAsync(Guid id,string stage,string input,CancellationToken ct)
    {
        using var workspace = WorkerScheduler.Workspace.Open(stage,input);
        await using var scheduler=await WorkerScheduler.OpenAsync(ct);
        await workspace.RequireCleanAsync(ct);
        await using(var check=await scheduler.BeginTransactionAsync(ct))
        {
            await WorkerScheduler.RequireNoRunningAsync(scheduler,check,ct);
            if(await IsSealedAsync(scheduler,check,id,ct))throw new InvalidOperationException("Generation sealed.");
            await check.CommitAsync(ct);
        }
        var attempt=await NextAsync(scheduler,null,id,ct);
        if(attempt is null){WorkerProcess.Write(new {generationId=id,state="complete"});return;}
        var score=await ReplayVerification.RecalculateAsync(scheduler,workspace,attempt.Value,ct);
        await using var tx=await scheduler.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(scheduler,tx,ct);
        if(await IsSealedAsync(scheduler,tx,id,ct))throw new InvalidOperationException("Generation sealed.");
        // Judgement is unchanged: reject any changed count/combo/accuracy
        // rather than silently publishing a different scoring result.
        await using var insert=Command(scheduler,tx,$"""
            INSERT INTO score_recalculation_values(generation_id,attempt_id,pp,stars)
            SELECT @id,a.id,@pp,@stars FROM attempts a JOIN verified_scores v ON v.attempt_id=a.id
            WHERE a.id=@attempt AND ({Eligible})
              AND v.perfect=@perfect AND v.good=@good AND v.bad=@bad AND v.miss=@miss
              AND v.max_combo=@combo AND abs(v.accuracy_percent-@accuracy)<1e-9
            """,id);
        insert.Parameters.AddWithValue("attempt",attempt.Value);
        insert.Parameters.AddWithValue("pp",score.Pp);
        insert.Parameters.AddWithValue("stars",score.Stars);
        insert.Parameters.AddWithValue("perfect",score.Grades.Perfect);
        insert.Parameters.AddWithValue("good",score.Grades.Good);
        insert.Parameters.AddWithValue("bad",score.Grades.Bad);
        insert.Parameters.AddWithValue("miss",score.Grades.Miss);
        insert.Parameters.AddWithValue("combo",score.MaxCombo);
        insert.Parameters.AddWithValue("accuracy",score.AccuracyPercent);
        if(await insert.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Score no longer reproduces.");
        await tx.CommitAsync(ct);
        WorkerProcess.Write(new {generationId=id,attemptId=attempt.Value,state="computed"});
    }

    internal static async Task<int> RunAsync(string[] args,CancellationToken ct)
    {
        await using var db=Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        if(!await Database.ReadyAsync(db,ct))throw new InvalidOperationException("Database schema not ready.");
        if(args is ["run-one",var runId,var stage,var input])
        {
            await RunOneAsync(ParseId(runId),stage,input,ct);return 0;
        }
        await using var c=await db.OpenConnectionAsync(ct);
        if(args is ["status",var statusId])
        {
            var id=ParseId(statusId);
            await using var q=Command(c,null,$"""
                SELECT g.sealed_at IS NOT NULL,active.generation_id=g.id,
                    (SELECT count(*) FROM score_recalculation_values x WHERE x.generation_id=g.id),
                    (SELECT count(*) FROM attempts a JOIN verified_scores v ON v.attempt_id=a.id
                     WHERE ({Eligible}) AND NOT EXISTS(SELECT 1 FROM score_recalculation_values x
                         WHERE x.generation_id=g.id AND x.attempt_id=a.id)),
                    (SELECT COALESCE(max(abs(x.pp-v.pp)),0) FROM score_recalculation_values x
                     JOIN verified_scores v ON v.attempt_id=x.attempt_id WHERE x.generation_id=g.id)
                FROM score_recalculation_generations g CROSS JOIN score_recalculation_active active
                WHERE g.id=@id AND active.singleton
                  AND g.judgement_version=@judgement AND g.difficulty_version=@difficulty AND g.performance_version=@performance
                """,id);
            await using var row=await q.ExecuteReaderAsync(ct);
            if(!await row.ReadAsync(ct))throw new InvalidOperationException("Unknown generation.");
            WorkerProcess.Write(new {generationId=id,sealedGeneration=row.GetBoolean(0),
                active=!row.IsDBNull(1)&&row.GetBoolean(1),computed=row.GetInt64(2),
                remaining=row.GetInt64(3),maxPpDelta=row.GetDouble(4)});
            return 0;
        }
        await using var tx=await c.BeginTransactionAsync(ct);
        await GlobalRanking.LockAsync(c,tx,ct);
        if(args is ["start"])
        {
            var id=Guid.NewGuid();
            await using var q=Command(c,tx,"""
                INSERT INTO score_recalculation_generations(id,judgement_version,difficulty_version,performance_version)
                VALUES (@id,@judgement,@difficulty,@performance)
                """,id);
            await q.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            WorkerProcess.Write(new {generationId=id,state="building"});return 0;
        }
        if(args is ["discard",var discardId])
        {
            var id=ParseId(discardId);
            await using var q=Command(c,tx,"DELETE FROM score_recalculation_generations WHERE id=@id",id);
            if(await q.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Unknown generation.");
            // Active generation is protected by the foreign key.
            await tx.CommitAsync(ct);WorkerProcess.Write(new {generationId=id,state="discarded"});return 0;
        }
        if(args is ["activate",var activateId])
        {
            Guid? id=activateId=="original"?null:ParseId(activateId);
            if(id.HasValue&&!await IsSealedAsync(c,tx,id.Value,ct))
            {
                if(await NextAsync(c,tx,id.Value,ct) is not null)throw new InvalidOperationException("Generation incomplete.");
                await using var seal=Command(c,tx,"UPDATE score_recalculation_generations SET sealed_at=now() WHERE id=@id",id.Value);
                await seal.ExecuteNonQueryAsync(ct);
            }
            await using var switcher=c.CreateCommand();
            switcher.Transaction=tx;
            switcher.CommandText="UPDATE score_recalculation_active SET generation_id=@generation WHERE singleton";
            switcher.Parameters.Add("generation",NpgsqlTypes.NpgsqlDbType.Uuid).Value=(object?)id??DBNull.Value;
            if(await switcher.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Missing active pointer.");
            await GlobalRanking.RefreshLockedAsync(c,tx,ct);
            await tx.CommitAsync(ct);WorkerProcess.Write(new {generationId=id,state="active"});return 0;
        }
        throw new ArgumentException("Invalid recalculation command.");
    }

    private static Guid ParseId(string value) =>
        Guid.TryParseExact(value,"D",out var id)&&id!=Guid.Empty?id:throw new ArgumentException("Invalid generation.");
}
