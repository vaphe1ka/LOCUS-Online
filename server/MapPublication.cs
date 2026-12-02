using Npgsql;

namespace Locus.Server;

// The only real publication writer. The caller owns the trusted player
// identity and the in-process stored receipt; neither is deserialized from
// an upload. No transaction or DB connection is held during worker jobs.
internal static class MapPublication
{
    internal sealed class BaseConflict : Exception { }
    internal sealed record PublishedDifficulty(Guid DifficultyId, Guid RevisionId, string AuthoringId, Guid CompetitionId);
    private sealed record CurrentCompetition(Guid Id, string Gameplay, string Audio, int Version, long Duration, bool Ranked);
    internal sealed record Receipt(Guid PublicationId, Guid SetId, IReadOnlyList<PublishedDifficulty> Difficulties);

    internal static async Task<Receipt> PublishAsync(NpgsqlDataSource db, Guid ownerId,
        PackageStorage.StoredPackage package, CancellationToken ct, PublicationQueue.Job? job = null)
    {
        if (job is not null) throw new InvalidOperationException("Queued publication requires the scheduler connection.");
        await using var connection = await db.OpenConnectionAsync(ct);
        return await PublishAsync(connection, ownerId, package, ct);
    }

    internal static async Task<Receipt> PublishAsync(NpgsqlConnection connection, Guid ownerId,
        PackageStorage.StoredPackage package, CancellationToken ct, PublicationQueue.Job? job = null)
    {
        var inspection = package.Preparation.Inspection;
        var audio = package.Preparation.Audio.Audio ?? throw new InvalidOperationException("Missing decoded audio.");
        await using var tx = await connection.BeginTransactionAsync(ct);
        // Same lock order as rank moderation/replay approval. Changing the
        // active competition invalidates global PP atomically.
        await GlobalRanking.LockAsync(connection, tx, ct);

        NpgsqlCommand Command(string sql, params (string Name, object Value)[] args)
        {
            var command = new NpgsqlCommand(sql, connection, tx);
            foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
            return command;
        }
        async Task Execute(string sql, params (string Name, object Value)[] args)
        {
            await using var command = Command(sql, args);
            await command.ExecuteNonQueryAsync(ct);
        }
        async Task<Guid> Id(string sql, params (string Name, object Value)[] args)
        {
            await using var command = Command(sql, args);
            return (Guid)(await command.ExecuteScalarAsync(ct)
                ?? throw new InvalidOperationException("Publication identity missing."));
        }

        // Serialize account disable with publication commit. Identity is
        // never read from the package metadata.
        await using (var active = Command("SELECT id FROM players WHERE id=@owner AND active FOR SHARE",
            ("owner", ownerId)))
            if (await active.ExecuteScalarAsync(ct) is not Guid)
                throw new UnauthorizedAccessException("Inactive publication owner.");

        if(job is not null)
        {
            await using var epoch=Command("""
                SELECT j.id FROM publication_jobs j JOIN players p ON p.id=j.owner_id
                WHERE j.id=@job AND p.id=@owner AND j.account_epoch=p.account_epoch
                    AND j.state='running' AND j.runs=@runs
                """,("job",job.Id),("owner",ownerId),("runs",job.Runs));
            if(await epoch.ExecuteScalarAsync(ct) is not Guid)throw new UnauthorizedAccessException("Revoked publication job.");
        }

        // Unique owner/authoring identity and row lock serialize all
        // publications for this set, including concurrent first imports.
        // Do not update mutable metadata before checking idempotency.
        var setId = await Id("""
            INSERT INTO song_sets(id, owner_id, authoring_id, title, artist)
            VALUES (@id,@owner,@authoring,@title,@artist)
            ON CONFLICT (owner_id, authoring_id) DO UPDATE SET authoring_id=EXCLUDED.authoring_id
            RETURNING id
            """, ("id", Guid.NewGuid()), ("owner", ownerId), ("authoring", inspection.SetId),
            ("title", inspection.Title), ("artist", inspection.Artist));

        long visibilityVersion;
        await using(var visible=Command("SELECT visibility_version FROM song_sets WHERE id=@set AND visibility='published'",("set",setId)))
        {
            if(await visible.ExecuteScalarAsync(ct) is not long epoch)throw new BaseConflict();
            visibilityVersion=epoch;
        }
        if (job is { UploadRuns: > 0 })
        {
            if (!job.HasPrecondition) throw new BaseConflict();
            if (job.ExpectedSetId is Guid expectedSet && job.ExpectedBasePublicationId is Guid basis)
            {
                if (setId != expectedSet || job.ExpectedVisibilityVersion!=visibilityVersion) throw new BaseConflict();
                await using var current = Command("""
                    SELECT EXISTS (
                        SELECT 1 FROM difficulties d JOIN revisions r ON r.difficulty_id=d.id
                        WHERE d.set_id=@set AND r.is_current AND r.package_publication_id=@base
                    ) AND NOT EXISTS (
                        SELECT 1 FROM difficulties d JOIN revisions r ON r.difficulty_id=d.id
                        WHERE d.set_id=@set AND r.is_current AND r.package_publication_id IS DISTINCT FROM @base
                    )
                    """, ("set", setId), ("base", basis));
                if (await current.ExecuteScalarAsync(ct) is not true) throw new BaseConflict();
            }
            else
            {
                // A create must never implicitly replace or restore a set.
                await using var exists = Command("SELECT EXISTS(SELECT 1 FROM map_publications WHERE set_id=@set)",
                    ("set", setId));
                if (await exists.ExecuteScalarAsync(ct) is true) throw new BaseConflict();
            }
        }

        Guid publicationId = Guid.Empty;
        // An explicit update may reuse the current publication only if
        // its bytes are unchanged. Re-uploading historical bytes creates
        // a new publication; it never reactivates old competition rows.
        // Operator imports retain their historical digest-idempotent behavior.
        if (job is not { HasPrecondition: true } || job.ExpectedBasePublicationId is not null)
        {
            var previousSql = job is { HasPrecondition: true }
                ? """
                  SELECT id FROM map_publications
                  WHERE id=@base AND set_id=@set AND archive_sha256=@hash AND difficulty_version=@version
                  """
                : """
                  SELECT id FROM map_publications
                  WHERE set_id=@set AND archive_sha256=@hash AND difficulty_version=@version
                  ORDER BY published_at,id LIMIT 1
                  """;
            await using var previous = Command(previousSql, ("set", setId),
                ("hash", package.Archive.Sha256), ("version", inspection.DifficultyVersion));
            if (job is { HasPrecondition: true })
                previous.Parameters.AddWithValue("base", job.ExpectedBasePublicationId!.Value);
            publicationId = await previous.ExecuteScalarAsync(ct) is Guid existing ? existing : Guid.Empty;
        }

        if (publicationId == Guid.Empty)
        {
            publicationId = Guid.NewGuid();
            await Execute("""
                INSERT INTO map_publications(id,set_id,archive_sha256,archive_bytes,title,artist,mapper,tags,
                    audio_sample_frames,audio_sample_rate,audio_channels,difficulty_version)
                VALUES (@id,@set,@hash,@bytes,@title,@artist,@mapper,@tags,@frames,@rate,@channels,@version)
                """, ("id", publicationId), ("set", setId), ("hash", package.Archive.Sha256),
                ("bytes", package.Archive.Bytes), ("title", inspection.Title), ("artist", inspection.Artist),
                ("mapper",inspection.Mapper),("tags",inspection.Tags.ToArray()),("frames", audio.SampleFrames), ("rate", audio.SampleRate), ("channels", audio.Channels),
                ("version", inspection.DifficultyVersion));
            if(package.Thumbnail is { } thumb)
                await Execute("UPDATE map_publications SET thumbnail_sha256=@hash WHERE id=@id",
                    ("hash",thumb.Sha256),("id",publicationId));
            foreach (var file in package.Files)
                await Execute("""
                    INSERT INTO map_publication_files(publication_id,name,sha256,bytes)
                    VALUES (@id,@name,@hash,@bytes)
                    """, ("id", publicationId), ("name", file.Name),
                    ("hash", file.Blob.Sha256), ("bytes", file.Blob.Bytes));

            // Read the previous active competition in one bounded query,
            // before replacing the current package pointers.
            var prior = new Dictionary<string, CurrentCompetition>(StringComparer.Ordinal);
            await using (var current = Command("""
                SELECT d.authoring_id,r.competition_id,r.gameplay_sha256,r.audio_sha256,
                    r.difficulty_version,r.audio_duration_ms,r.ranked
                FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
                WHERE d.set_id=@set AND r.is_current
                """, ("set", setId)))
            await using (var rows = await current.ExecuteReaderAsync(ct))
                while (await rows.ReadAsync(ct))
                    prior.Add(rows.GetString(0), new(rows.GetGuid(1), rows.GetString(2),
                        rows.GetString(3), rows.GetInt32(4), rows.GetInt64(5), rows.GetBoolean(6)));
            var removedRanked = prior.Values.Where(c => c.Ranked).Select(c => c.Id).ToHashSet();

            // A package is a complete set snapshot. Omitted current members
            // are explicitly withdrawn, including their historical revisions.
            // Other members retain their old immutable replay inputs.
            var members = inspection.Difficulties.Select(chart => chart.DifficultyId).ToArray();
            await Execute("""
                INSERT INTO difficulty_removal_audit(difficulty_id,publication_id,actor_id,reason)
                SELECT d.id,@package,@owner,'snapshot_removal'
                FROM difficulties d JOIN revisions r ON r.difficulty_id=d.id
                WHERE d.set_id=@set AND r.is_current AND NOT (d.authoring_id=ANY(@members))
                """, ("package", publicationId), ("owner", ownerId), ("set", setId), ("members", members));
            await Execute("""
                UPDATE revisions r SET publication='withdrawn',ranked=false,is_current=false
                FROM difficulties d WHERE r.difficulty_id=d.id AND d.set_id=@set
                    AND r.publication='published' AND NOT (d.authoring_id=ANY(@members))
                """, ("set", setId), ("members", members));
            await CompetitionReview.ResetSetAsync(connection,tx,setId,ownerId,members,"Difficulty removed from publication",ct);
            await Execute("""
                UPDATE revisions r SET is_current=false FROM difficulties d
                WHERE r.difficulty_id=d.id AND d.set_id=@set AND r.is_current
                """, ("set", setId));
            await Execute("UPDATE song_sets SET title=@title, artist=@artist, mapper=@mapper,tags=@tags WHERE id=@set",
                ("title", inspection.Title), ("artist", inspection.Artist), ("mapper",inspection.Mapper),
                ("tags",inspection.Tags.ToArray()),("set", setId));

            foreach (var chart in inspection.Difficulties)
            {
                var difficultyId = await Id("""
                    INSERT INTO difficulties(id,set_id,authoring_id) VALUES (@id,@set,@authoring)
                    ON CONFLICT (set_id,authoring_id) DO UPDATE SET authoring_id=EXCLUDED.authoring_id
                    RETURNING id
                    """, ("id", Guid.NewGuid()), ("set", setId), ("authoring", chart.DifficultyId));
                var revisionId = Guid.NewGuid();
                var competitionId = revisionId;
                var ranked = false;
                if (prior.TryGetValue(chart.DifficultyId, out var previousChart) &&
                    previousChart.Gameplay == chart.GameplaySha256 &&
                    previousChart.Audio == inspection.Audio.Sha256 &&
                    previousChart.Version == inspection.DifficultyVersion &&
                    previousChart.Duration == audio.DurationMs)
                {
                    competitionId = previousChart.Id;
                    ranked = previousChart.Ranked;
                    removedRanked.Remove(competitionId);
                }
                await Execute("""
                    INSERT INTO revisions(id,difficulty_id,title,gameplay_sha256,manifest_sha256,chart_sha256,
                        audio_sha256,package_key,audio_duration_ms,difficulty_version,stars,key_presses,
                        publication,ranked,is_current,published_at,package_publication_id,competition_id)
                    VALUES (@id,@difficulty,@title,@gameplay,@manifest,@chart,@audio,@key,@duration,
                        @version,@stars,@presses,'published',@ranked,true,now(),@package,@competition)
                    """, ("id", revisionId), ("difficulty", difficultyId), ("title", chart.Title),
                    ("gameplay", chart.GameplaySha256), ("manifest", inspection.Manifest.Sha256),
                    ("chart", chart.Content.Sha256), ("audio", inspection.Audio.Sha256),
                    ("key", package.Archive.Key), ("duration", audio.DurationMs),
                    ("version", inspection.DifficultyVersion), ("stars", chart.Stars),
                    ("presses", chart.KeyPresses), ("package", publicationId),
                    ("ranked", ranked), ("competition", competitionId));
            }
            // Metadata-only replacements keep the same contributions. A
            // removed/changed ranked competition must disappear at commit.
            if (removedRanked.Count > 0) await GlobalRanking.RefreshCompetitionsLockedAsync(connection, tx, removedRanked.ToArray(), ct);
        }

        // The trusted operator may retrieve historical immutable identities.
        // Authenticated retries return their original job receipt instead.
        var result = new List<PublishedDifficulty>();
        await using (var command = Command("""
            SELECT d.id,r.id,d.authoring_id,r.competition_id FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
            WHERE r.package_publication_id=@package ORDER BY d.authoring_id
            """, ("package", publicationId)))
        await using (var rows = await command.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct))
                result.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetString(2), rows.GetGuid(3)));
        if (result.Count != inspection.Difficulties.Count)
            throw new InvalidOperationException("Incomplete publication.");
        if (job is not null)
        {
            // Bind success to the exact running request in the same commit
            // as its new pointers. A crash cannot leave a committed update
            // with a stale expected base awaiting a second application.
            await using var finish = Command("""
                UPDATE publication_jobs SET state='succeeded',publication_id=@publication,finished_at=now()
                WHERE id=@job AND owner_id=@owner AND state='running'
                    AND archive_sha256=@hash AND archive_bytes=@bytes AND runs=@runs
                """, ("publication", publicationId), ("job", job.Id), ("owner", ownerId), ("runs",job.Runs),
                ("hash", package.Archive.Sha256), ("bytes", package.Archive.Bytes));
            if (await finish.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("Publication claim lost.");
        }
        await tx.CommitAsync(ct);
        return new(publicationId, setId, result.AsReadOnly());
    }

    // Private operator entry point only. The future authenticated ingestion
    // queue supplies a server-resolved owner instead of an operator argument.
    internal static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args.Length != 3 || !Guid.TryParseExact(args[0], "D", out var owner) || owner == Guid.Empty)
            throw new ArgumentException("Usage: publish-map PLAYER_ID ARCHIVE STAGE");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(7));
        await using var db = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
        if (!await Database.ReadyAsync(db, budget.Token))
            throw new InvalidOperationException("Database schema not ready.");
        await using (var check = db.CreateCommand("SELECT id FROM players WHERE id=@owner AND active"))
        {
            check.Parameters.AddWithValue("owner", owner);
            if (await check.ExecuteScalarAsync(budget.Token) is not Guid)
                throw new UnauthorizedAccessException("Inactive publication owner.");
        }
        var store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
        using var references = store.TryLockIngress(exclusive: false) ??
            throw new IOException("Object store maintenance active.");
        var package = await PackageStorage.StoreAsync(args[1], args[2], budget.Token);
        if (package is null)
        {
            WorkerProcess.Write(new WorkerContract.Rejection());
            return 2;
        }
        var receipt = await PublishAsync(db, owner, package, budget.Token);
        WorkerProcess.Write(receipt);
        return 0;
    }
}
