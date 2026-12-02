using Npgsql;

namespace Locus.Server;

// The catalog is mutable, but delivery is by immutable revision ID.
// No user-supplied blob keys, paths, archive parsing or Docker access.
internal static class MapDelivery
{
    // Used by both the exact revision lookup and the downloadable catalog.
    // The query aliases r and p refer to revision and publication.
    internal const string Deliverable = """
        r.package_key='sha256/'||p.archive_sha256
        AND r.difficulty_version=p.difficulty_version
        AND NOT EXISTS (
            SELECT 1 FROM revisions sibling
            WHERE sibling.package_publication_id=p.id AND sibling.publication<>'published')
        """;
    private const string Route = "/api/v1/revisions/{id:guid}/package";
    private sealed record Descriptor(Guid RevisionId, Guid DifficultyId, Guid SetId, Guid PublicationId,
        string AuthoringDifficultyId, string GameplaySha256, string ManifestSha256,
        string ChartSha256, string AudioSha256, string ArchiveSha256, long ArchiveBytes,
        long AudioDurationMs, int DifficultyVersion);

    // Private single-process limit. A distributed deployment needs shared
    // admission and bandwidth controls at the object delivery boundary.
    internal sealed class DownloadSlots
    {
        private readonly HashSet<Guid> owners = new();
        internal bool TryEnter(Guid owner)
        {
            lock (owners) return owners.Count < 2 && owners.Add(owner);
        }
        internal void Exit(Guid owner)
        {
            lock (owners) owners.Remove(owner);
        }
    }

    internal static void Map(WebApplication app)
    {
        if (!app.Configuration.GetValue<bool>("Delivery:HttpEnabled")) return;
        IBlobStore store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
        var slots = new DownloadSlots();
        PublicScoreApi.Map(app,store,slots);
        app.MapGet("/api/v1/maps/downloadable", ReadApi.DownloadableMaps).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet("/api/v1/maps/sets/{id:guid}",ReadApi.SetDetail).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet("/api/v1/maps/sets/{id:guid}/thumbnail/{publicationId:guid}",
            (Guid id,Guid publicationId,HttpContext http,CurrentPlayer player,NpgsqlDataSource db)=>
                ThumbnailAsync(id,publicationId,http,player,db,store,slots)).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet(Route, DescribeAsync).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet(Route + "/archive", (Guid id, HttpContext http, CurrentPlayer player, NpgsqlDataSource db) =>
            DownloadAsync(id, http, player, db, store, slots)).RequireAuthorization(PlayerAuth.Policy);
    }

    private static async Task<string?> ThumbnailHashAsync(NpgsqlDataSource db,Guid id,Guid publicationId,
        Guid owner,CancellationToken ct)
    {
        await using var command=db.CreateCommand($"""
            SELECT p.thumbnail_sha256 FROM map_publications p
            JOIN song_sets s ON s.id=p.set_id
            JOIN difficulties d ON d.set_id=s.id
            JOIN revisions r ON r.difficulty_id=d.id AND r.package_publication_id=p.id
            WHERE s.id=@set AND p.id=@publication AND s.visibility='published'
                AND r.is_current AND r.publication='published' AND ({Deliverable})
                AND EXISTS (SELECT 1 FROM players WHERE id=@owner AND active)
            LIMIT 1
            """);
        command.Parameters.AddWithValue("set",id);
        command.Parameters.AddWithValue("publication",publicationId);
        command.Parameters.AddWithValue("owner",owner);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<IResult> ThumbnailAsync(Guid id,Guid publicationId,HttpContext http,
        CurrentPlayer player,NpgsqlDataSource db,IBlobStore store,DownloadSlots slots)
    {
        if(id==Guid.Empty||publicationId==Guid.Empty||http.Request.Headers.ContainsKey("Range"))
            return Results.BadRequest();
        var owner=player.Value?.Id??throw new InvalidOperationException("Missing authorized player.");
        if(!slots.TryEnter(owner))return Results.StatusCode(429);
        try
        {
            using var budget=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            budget.CancelAfter(TimeSpan.FromSeconds(10));
            var ct=budget.Token;
            var hash=await ThumbnailHashAsync(db,id,publicationId,owner,ct);
            if(hash is null)return Results.NotFound();
            await using var stream=await store.OpenVerifiedAsync(new(WorkerMedia.ThumbnailBytes,hash),ct);
            var pixels=new byte[WorkerMedia.ThumbnailBytes];
            await stream.ReadExactlyAsync(pixels,ct);
            if(await ThumbnailHashAsync(db,id,publicationId,owner,ct)!=hash)return Results.NotFound();
            http.Response.Headers["X-Content-Type-Options"]="nosniff";
            http.Response.Headers["X-Content-SHA256"]=hash;
            // Deliberately not a browser-decodable media format. A fixed
            // raster never invokes a client-side untrusted image decoder.
            return Results.Bytes(pixels,"application/octet-stream");
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return Results.StatusCode(e is OperationCanceledException?408:503);
        }
        finally {slots.Exit(owner);}
    }

    private static async Task<Descriptor?> FindAsync(NpgsqlDataSource db, Guid id, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            SELECT r.id,d.id,d.set_id,p.id,d.authoring_id,r.gameplay_sha256,
                   r.manifest_sha256,r.chart_sha256,r.audio_sha256,p.archive_sha256,
                   p.archive_bytes,r.audio_duration_ms,r.difficulty_version
            FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
            JOIN map_publications p ON p.id=r.package_publication_id AND p.set_id=d.set_id
            JOIN song_sets s ON s.id=d.set_id
            WHERE r.id=@id AND r.publication='published' AND s.visibility='published'
              AND ({Deliverable})
            """);
        command.Parameters.AddWithValue("id", id);
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return new(row.GetGuid(0),row.GetGuid(1),row.GetGuid(2),row.GetGuid(3),
            row.GetString(4),row.GetString(5),row.GetString(6),row.GetString(7),
            row.GetString(8),row.GetString(9),row.GetInt64(10),row.GetInt64(11),row.GetInt32(12));
    }

    private static async Task<IResult> DescribeAsync(Guid id, NpgsqlDataSource db, CancellationToken ct)
    {
        var descriptor = await FindAsync(db, id, ct);
        return descriptor is null ? Results.NotFound() : Results.Ok(descriptor);
    }

    private static async Task DownloadAsync(Guid id, HttpContext http, CurrentPlayer player,
        NpgsqlDataSource db, IBlobStore store, DownloadSlots slots)
    {
        var owner = player.Value?.Id ?? throw new InvalidOperationException("Missing authorized player.");
        // A complete archive is the initial transport; no ambiguous partial
        // content or resumable download until the client supports it.
        if (http.Request.Headers.ContainsKey("Range"))
        {
            http.Response.StatusCode = 400;
            return;
        }
        if (!slots.TryEnter(owner))
        {
            http.Response.StatusCode = 429;
            return;
        }
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            budget.CancelAfter(TimeSpan.FromMinutes(3));
            var ct = budget.Token;
            var descriptor = await FindAsync(db, id, ct);
            if (descriptor is null)
            {
                http.Response.StatusCode = 404;
                return;
            }
            await using var source = await store.OpenVerifiedAsync(
                new(descriptor.ArchiveBytes, descriptor.ArchiveSha256), ct);
            // Hash verification may take time; recheck visibility and active
            // player before sending headers. No DB connection is held during
            // the transfer. Revocation does not retract bytes already sent.
            if (await FindAsync(db, id, ct) != descriptor)
            {
                http.Response.StatusCode = 404;
                return;
            }
            await using (var active = db.CreateCommand("SELECT id FROM players WHERE id=@id AND active"))
            {
                active.Parameters.AddWithValue("id", owner);
                if (await active.ExecuteScalarAsync(ct) is not Guid)
                {
                    http.Response.StatusCode = 403;
                    return;
                }
            }
            http.Response.ContentType = "application/octet-stream";
            http.Response.ContentLength = descriptor.ArchiveBytes;
            http.Response.Headers["X-Content-SHA256"] = descriptor.ArchiveSha256;
            http.Response.Headers["Content-Disposition"] = "attachment; filename=\"map.locuspack\"";
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            await source.CopyToAsync(http.Response.Body, 65536, ct);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (http.Response.HasStarted || http.RequestAborted.IsCancellationRequested) http.Abort();
            else
            {
                http.Response.ContentLength = null;
                http.Response.ContentType = null;
                http.Response.Headers.Remove("X-Content-SHA256");
                http.Response.Headers.Remove("Content-Disposition");
                http.Response.StatusCode = e is OperationCanceledException ? 408 : 503;
            }
        }
        finally { slots.Exit(owner); }
    }
}
