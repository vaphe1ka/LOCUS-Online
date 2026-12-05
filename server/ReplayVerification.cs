using System.Globalization;
using Npgsql;

namespace Locus.Server;

// The scheduler reads only immutable server metadata and stored bytes.
// C++ evaluates the replay; C# checks the transport contract and persists
// exactly the typed result. Rank approval is a separate operator policy.
internal static class ReplayVerification
{
    private sealed record Job(Guid Id, Guid Owner, Guid Revision, Guid Publication,
        string AuthoringId, string GameplayHash, long Duration, int Rate, uint Flags, uint Seed,
        int Judgement, int Difficulty, int Performance, int Keys, WorkerContract.Digest Replay,
        string ManifestHash, string ChartHash, string AudioHash);
    private sealed record FileEntry(string Name, WorkerContract.Digest Digest);
    internal sealed record Result(Guid AttemptId, string State);
    internal sealed record ScoreView(Guid AttemptId, int Perfect, int Good, int Bad, int Miss,
        int MaxCombo, double AccuracyPercent, int DifficultyVersion, int PerformanceVersion,
        double Pp, bool RankApproved, double Stars, int TimedHits, double MeanErrorMs,
        double UnstableRate, int[] Histogram);

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? tx,
        string sql, params (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, tx);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private sealed record Claim(Guid Id,double? QueueWaitMs);

    private static async Task<Claim?> ClaimAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        await WorkerScheduler.RequireNoRunningAsync(connection, tx, ct);
        await using var command = Command(connection, tx, """
            UPDATE attempts SET state='running', verification_runs=verification_runs+1
            WHERE id=(SELECT id FROM attempts WHERE state='queued' ORDER BY received_at,id LIMIT 1 FOR UPDATE)
            RETURNING id, (extract(epoch FROM running_at-queued_at)*1000)::double precision
            """);
        Claim? claim;
        await using(var rows=await command.ExecuteReaderAsync(ct))
            claim=await rows.ReadAsync(ct) ? new(rows.GetGuid(0),rows.IsDBNull(1)?null:rows.GetDouble(1)) : null;
        await tx.CommitAsync(ct);
        return claim;
    }

    private static async Task<Job> LoadAsync(NpgsqlConnection connection, Guid id, CancellationToken ct, bool recalculation=false)
    {
        await using var command = Command(connection, null, """
            SELECT a.id,a.player_id,a.revision_id,p.id,d.authoring_id,r.gameplay_sha256,r.audio_duration_ms,
                a.rate_percent,a.mod_flags,a.mod_seed,a.judgement_version,a.difficulty_version,
                a.performance_version,r.key_presses,a.replay_bytes,a.replay_sha256,
                r.manifest_sha256,r.chart_sha256,r.audio_sha256
            FROM attempts a JOIN revisions r ON r.id=a.revision_id
            JOIN difficulties d ON d.id=r.difficulty_id
            JOIN map_publications p ON p.id=r.package_publication_id AND p.set_id=d.set_id
            WHERE a.id=@id AND a.state=@state AND r.difficulty_version=a.difficulty_version
                AND p.difficulty_version=a.difficulty_version
            """, ("id", id),("state",recalculation?"verified":"running"));
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) throw new InvalidOperationException("Missing immutable verification inputs.");
        return new(row.GetGuid(0), row.GetGuid(1), row.GetGuid(2), row.GetGuid(3), row.GetString(4),
            row.GetString(5), row.GetInt64(6), row.GetInt32(7), (uint)row.GetInt32(8),
            (uint)row.GetInt64(9), row.GetInt32(10), row.GetInt32(11), row.GetInt32(12),
            row.GetInt32(13), new(row.GetInt64(14), row.GetString(15)), row.GetString(16),
            row.GetString(17), row.GetString(18));
    }

    private static async Task<bool> EligibleAsync(NpgsqlConnection connection, NpgsqlTransaction? tx,
        Job job, CancellationToken ct)
    {
        // Same lock order as issuance/publication: player, then revision.
        var suffix = tx is null ? "" : " FOR SHARE";
        await using (var player = Command(connection, tx,
            "SELECT p.id FROM players p WHERE p.id=@id AND p.active AND EXISTS(SELECT 1 FROM attempts a WHERE a.id=@attempt AND a.player_id=p.id AND a.account_epoch=p.account_epoch)" + suffix, ("id", job.Owner),("attempt",job.Id)))
            if (await player.ExecuteScalarAsync(ct) is not Guid) return false;
        await using var map = Command(connection, tx,
            """
            SELECT r.id FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
            JOIN song_sets s ON s.id=d.set_id JOIN attempts a ON a.id=@attempt AND a.revision_id=r.id
            WHERE r.id=@id AND r.publication='published' AND s.visibility='published'
                AND a.visibility_version=s.visibility_version
            """ + (tx is null?"":" FOR SHARE OF r,s"), ("id", job.Revision),("attempt",job.Id));
        return await map.ExecuteScalarAsync(ct) is Guid;
    }

    private static async Task<List<FileEntry>> InventoryAsync(NpgsqlConnection connection, Job job, CancellationToken ct)
    {
        await using var command = Command(connection, null, """
            SELECT name,bytes,sha256 FROM map_publication_files
            WHERE publication_id=@id ORDER BY name
            """, ("id", job.Publication));
        await using var row = await command.ExecuteReaderAsync(ct);
        var files = new List<FileEntry>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        while (await row.ReadAsync(ct))
        {
            var name = row.GetString(0);
            var digest = new WorkerContract.Digest(row.GetInt64(1), row.GetString(2));
            _ = BlobReference.FromDigest(digest);
            // No archive extraction in the scheduler; use the validated
            // flat publication inventory, defending again against bad paths.
            if (files.Count >= 256 || name.Length == 0 || name is "." or ".." ||
                name.Any(c => c < 32 || c == 127 || c == '/' || c == '\\' || c == ':' || c == ',' || c == '"') ||
                !names.Add(name) || digest.Bytes > 256L * 1024 * 1024 ||
                (total += digest.Bytes) > BlobReference.MaxBytes)
                throw new InvalidOperationException("Invalid stored inventory.");
            files.Add(new(name, digest));
        }
        if (!files.Any(f => f.Name == "set.locus.json" && f.Digest.Sha256 == job.ManifestHash) ||
            !files.Any(f => Path.GetExtension(f.Name) == ".json" && f.Name != "set.locus.json" && f.Digest.Sha256 == job.ChartHash) ||
            !files.Any(f => (Path.GetExtension(f.Name).ToLowerInvariant() is ".wav" or ".mp3") && f.Digest.Sha256 == job.AudioHash))
            throw new InvalidOperationException("Missing revision content.");
        return files;
    }

    private static async Task<Result> FinishAsync(NpgsqlConnection connection, Job job,
        WorkerContract.Score? score, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        var autoApprove = RankPolicy.PrivateAutoApproval();
        // Even unapproved scores must serialize their final visibility check.
        await GlobalRanking.LockAsync(connection,tx,ct);
        if (!await EligibleAsync(connection, tx, job, ct)) score = null;
        var boardApproved = score is not null && autoApprove &&
            await RankPolicy.EligibleAsync(connection,tx,job.Owner,job.Revision,ct,false);
        var approved = boardApproved && await RankPolicy.EligibleAsync(connection,tx,job.Owner,job.Revision,ct);
        if (score is not null)
        {
            var g = score.Grades;
            await using var insert = Command(connection, tx, """
                INSERT INTO verified_scores(attempt_id,perfect,good,bad,miss,max_combo,accuracy_percent,
                    difficulty_version,performance_version,pp,rank_approved,board_approved,stars,timed_hits,
                    mean_error_ms,unstable_rate,histogram)
                VALUES (@id,@perfect,@good,@bad,@miss,@combo,@accuracy,@difficulty,@performance,
                    @pp,@approved,@boardApproved,@stars,@hits,@mean,@ur,@histogram)
                """, ("id", job.Id), ("perfect", g.Perfect), ("good", g.Good), ("bad", g.Bad),
                ("miss", g.Miss), ("combo", score.MaxCombo), ("accuracy", score.AccuracyPercent),
                ("difficulty", score.DifficultyVersion), ("performance", score.PerformanceVersion),
                ("pp", score.Pp), ("approved",approved), ("boardApproved",boardApproved), ("stars", score.Stars), ("hits", score.TimedHits),
                ("mean", score.MeanErrorMs), ("ur", score.UnstableRate), ("histogram", score.Histogram.ToArray()));
            await insert.ExecuteNonQueryAsync(ct);
        }
        var state = score is null ? "rejected" : "verified";
        await using (var update = Command(connection, tx, """
            UPDATE attempts SET state=@state WHERE id=@id AND state='running'
            """, ("id", job.Id), ("state", state)))
            if (await update.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("Verification claim lost.");
        if(approved)await GlobalRanking.RefreshPlayerLockedAsync(connection,tx,job.Owner,ct);
        await tx.CommitAsync(ct);
        return new(job.Id, state);
    }

    internal static async Task<Result?> RunOneAsync(string stage, string input, CancellationToken ct)
    {
        _ = RankPolicy.PrivateAutoApproval(); // validate before claiming work
        using var workspace = WorkerScheduler.Workspace.Open(stage, input);
        await using var scheduler = await WorkerScheduler.OpenAsync(ct);
        await workspace.RequireCleanAsync(ct);
        var claim = await ClaimAsync(scheduler, ct);
        if (claim is null) return null;
        using var telemetry=new JobTelemetry("replay",claim.Id,claim.QueueWaitMs);
        var job = await LoadAsync(scheduler, claim.Id, ct);
        var score = await EligibleAsync(scheduler,null,job,ct)
            ? await EvaluateAsync(scheduler,workspace,job,ct) : null;
        var result=await FinishAsync(scheduler,job,score,ct);
        return telemetry.Complete(result,result.State);
    }

    // Reuse the exact immutable input and worker pipeline, without changing
    // attempt state or approval. Current build supports only its own rules.
    internal static async Task<WorkerContract.Score> RecalculateAsync(NpgsqlConnection scheduler,
        WorkerScheduler.Workspace workspace,Guid attempt,CancellationToken ct)
    {
        var job=await LoadAsync(scheduler,attempt,ct,true);
        return await EvaluateAsync(scheduler,workspace,job,ct,historicalRecalculation:true)
            ?? throw new InvalidOperationException("Previously verified replay no longer reproduces.");
    }
    private static async Task<WorkerContract.Score?> EvaluateAsync(NpgsqlConnection scheduler,
        WorkerScheduler.Workspace workspace,Job job,CancellationToken ct,bool historicalRecalculation=false)
    {
        if (job.Judgement != WorkerContract.JudgementVersion ||
            job.Difficulty != WorkerContract.DifficultyVersion ||
            job.Performance != WorkerContract.PerformanceVersion)
            throw new InvalidOperationException("Unsupported stored verification versions.");

        // Hydrate existing immutable assets directly, not the original ZIP:
        // no repeated decompression or FFmpeg work for every play.
        var files = await InventoryAsync(scheduler, job, ct);
        foreach (var file in files)
            await workspace.CopyVerifiedAsync(file.Digest, Path.Combine(workspace.Stage, file.Name), ct);
        var replay = Path.Combine(workspace.Input, "input.replay");
        await workspace.CopyVerifiedAsync(job.Replay, replay, ct);
        var args = new[] { historicalRecalculation?"recalculate":"verify", workspace.Stage, job.AuthoringId, job.GameplayHash,
            job.Duration.ToString(CultureInfo.InvariantCulture), job.Rate.ToString(CultureInfo.InvariantCulture),
            job.Flags.ToString(CultureInfo.InvariantCulture), job.Seed.ToString(CultureInfo.InvariantCulture), replay };
        var (response, _) = await WorkerProcess.EvaluateAsync(args, ct);
        var score = response as WorkerContract.Score;
        if (score is not null && (score.KeyPresses != job.Keys || score.JudgementVersion != job.Judgement ||
            score.DifficultyVersion != job.Difficulty || score.PerformanceVersion != job.Performance))
            throw new InvalidOperationException("Score does not match stored revision.");
        if (score is null && response is not WorkerContract.Rejection)
            throw new InvalidOperationException("Unexpected verification response.");

        // Confirmed worker cleanup precedes release of the persistent slot.
        // Unexpected I/O or database failures leave the running claim held.
        workspace.CleanStage();
        File.Delete(replay);
        return score;
    }

    private static async Task<Result> RecoverAsync(Guid id, string stage, string input, CancellationToken ct)
    {
        using var workspace = WorkerScheduler.Workspace.Open(stage, input);
        await using var scheduler = await WorkerScheduler.OpenAsync(ct);
        await workspace.RequireCleanAsync(ct);
        await using var command = Command(scheduler, null, """
            UPDATE attempts SET state=CASE WHEN NOT EXISTS(SELECT 1 FROM players p
                WHERE p.id=player_id AND p.active AND p.account_epoch=attempts.account_epoch) THEN 'rejected'
                WHEN verification_runs<3 THEN 'queued' ELSE 'failed' END
            WHERE id=@id AND state='running' RETURNING state
            """, ("id", id));
        var state = await command.ExecuteScalarAsync(ct) as string
            ?? throw new InvalidOperationException("No matching interrupted verification.");
        return new(id, state);
    }

    internal static async Task<ScoreView?> FindScoreAsync(NpgsqlDataSource db, Guid owner, Guid request,
        CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            SELECT v.attempt_id,v.perfect,v.good,v.bad,v.miss,v.max_combo,v.accuracy_percent,
                v.difficulty_version,v.performance_version,v.pp,v.rank_approved,v.stars,
                v.timed_hits,v.mean_error_ms,v.unstable_rate,v.histogram
            FROM effective_verified_scores v JOIN attempts a ON a.id=v.attempt_id
            WHERE a.player_id=@owner AND a.idempotency_key=@request AND a.state='verified'
            """);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("request", request);
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return new(row.GetGuid(0), row.GetInt32(1), row.GetInt32(2), row.GetInt32(3), row.GetInt32(4),
            row.GetInt32(5), row.GetDouble(6), row.GetInt32(7), row.GetInt32(8), row.GetDouble(9),
            row.GetBoolean(10), row.GetDouble(11), row.GetInt32(12), row.GetDouble(13), row.GetDouble(14),
            row.GetFieldValue<int[]>(15));
    }

    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(8));
        var token = budget.Token;
        await using var db = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        if (!await Database.ReadyAsync(db, token)) throw new InvalidOperationException("Database schema not ready.");
        switch (args)
        {
            case ["run-one", var stage, var input]:
                var result = await RunOneAsync(stage, input, token);
                if (result is null) WorkerProcess.Write(new { state = "idle" });
                else WorkerProcess.Write(result);
                return 0;
            case ["recover", var id, var recoveryStage, var recoveryInput, "--reconciled"]:
                WorkerProcess.Write(await RecoverAsync(Guid.ParseExact(id, "D"), recoveryStage, recoveryInput, token));
                return 0;
            default: throw new ArgumentException("Invalid replay queue command.");
        }
    }
}
