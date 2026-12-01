using Npgsql;
using NpgsqlTypes;

namespace Locus.Server;

// Owner-scoped current package identities. Historical receipts are immutable
// and are not a substitute for this current snapshot.
internal static class OwnerLibraryApi
{
    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/me/sets", ListAsync).RequireAuthorization(PlayerAuth.Policy);
        app.MapGet("/api/v1/me/sets/{id:guid}", DetailAsync).RequireAuthorization(PlayerAuth.Policy);
        if(app.Configuration.GetValue<bool>("Publication:HttpEnabled"))
            app.MapPut("/api/v1/me/sets/{id:guid}/visibility", SetVisibilityApi.ChangeAsync).RequireAuthorization(PlayerAuth.Policy);
    }

    private sealed record SetEntry(Guid SetId, string AuthoringId, Guid PublicationId,
        string Title, string Artist, string Visibility, long VisibilityVersion);
    private sealed record DifficultyEntry(Guid DifficultyId, string AuthoringId,
        Guid RevisionId, string Title, string GameplaySha256, bool Ranked, Guid CompetitionId);

    private static Guid Owner(CurrentPlayer player) =>
        player.Value?.Id ?? throw new InvalidOperationException("Missing authorized player.");

    private static async Task<IResult> ListAsync(CurrentPlayer player, NpgsqlDataSource db,
        Guid? after, int? limit, string? authoringId, CancellationToken ct)
    {
        var count = limit ?? 50;
        if (count is < 1 or > 100 || (authoringId is not null &&
            (after is not null || string.IsNullOrWhiteSpace(authoringId) ||
             System.Text.Encoding.UTF8.GetByteCount(authoringId) > 128 ||
             authoringId.Any(char.IsControl)))) return Results.BadRequest();
        // The existing unique (owner_id, authoring_id) index serves the
        // keyset order. A foreign or unknown cursor yields an empty page.
        // Each real publication is a complete snapshot; all current charts
        // of a set therefore point at the same package publication.
        await using var command = db.CreateCommand("""
            SELECT s.id,s.authoring_id,p.id,p.title,p.artist,s.visibility,s.visibility_version
            FROM song_sets s
            JOIN LATERAL (
                SELECT mp.id,mp.title,mp.artist
                FROM difficulties d JOIN revisions r ON r.difficulty_id=d.id
                JOIN map_publications mp ON mp.id=r.package_publication_id AND mp.set_id=s.id
                WHERE d.set_id=s.id AND (r.is_current OR r.current_before_withdrawal)
                LIMIT 1
            ) p ON true
            WHERE s.owner_id=@owner
              AND (@authoring IS NULL OR s.authoring_id=@authoring)
              AND (@after IS NULL OR s.authoring_id > (
                  SELECT authoring_id FROM song_sets WHERE id=@after AND owner_id=@owner))
            ORDER BY s.authoring_id LIMIT @limit
            """);
        command.Parameters.AddWithValue("owner", Owner(player));
        command.Parameters.Add("authoring", NpgsqlDbType.Text).Value = (object?)authoringId ?? DBNull.Value;
        command.Parameters.Add("after", NpgsqlDbType.Uuid).Value = (object?)after ?? DBNull.Value;
        command.Parameters.AddWithValue("limit", count + 1);
        await using var rows = await command.ExecuteReaderAsync(ct);
        var items = new List<SetEntry>(count + 1);
        while (await rows.ReadAsync(ct))
            items.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetGuid(2),
                rows.GetString(3), rows.GetString(4),rows.GetString(5),rows.GetInt64(6)));
        var more = items.Count > count;
        if (more) items.RemoveAt(count);
        return Results.Ok(new { items, next = more ? items[^1].SetId : (Guid?)null });
    }

    private static async Task<IResult> DetailAsync(Guid id, CurrentPlayer player,
        NpgsqlDataSource db, CancellationToken ct)
    {
        // One statement snapshot: neither the publication identity nor its
        // chart list can be taken from a different concurrent publication.
        await using var command = db.CreateCommand("""
            SELECT s.id,s.authoring_id,p.id,p.title,p.artist,
                   d.id,d.authoring_id,r.id,r.title,r.gameplay_sha256,r.ranked,r.competition_id,
                   s.visibility,s.visibility_version
            FROM song_sets s JOIN difficulties d ON d.set_id=s.id
            JOIN revisions r ON r.difficulty_id=d.id
            JOIN map_publications p ON p.id=r.package_publication_id AND p.set_id=s.id
            WHERE s.id=@id AND s.owner_id=@owner AND (r.is_current OR r.current_before_withdrawal)
            ORDER BY d.authoring_id LIMIT 255
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", Owner(player));
        await using var rows = await command.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) return Results.NotFound();
        var set = new SetEntry(rows.GetGuid(0), rows.GetString(1), rows.GetGuid(2),
            rows.GetString(3), rows.GetString(4),rows.GetString(12),rows.GetInt64(13));
        var difficulties = new List<DifficultyEntry>();
        do
        {
            // The package protocol admits at most 254 difficulties.
            if (rows.GetGuid(2) != set.PublicationId || difficulties.Count == 254)
                throw new InvalidOperationException("Inconsistent current publication.");
            difficulties.Add(new(rows.GetGuid(5), rows.GetString(6), rows.GetGuid(7),
                rows.GetString(8), rows.GetString(9), rows.GetBoolean(10), rows.GetGuid(11)));
        } while (await rows.ReadAsync(ct));
        return Results.Ok(new { set.SetId, set.AuthoringId, set.PublicationId,
            set.Title, set.Artist, set.Visibility, set.VisibilityVersion, difficulties });
    }
}
