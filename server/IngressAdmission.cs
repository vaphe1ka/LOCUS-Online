using Npgsql;

namespace Locus.Server;

// One short PostgreSQL admission transaction for both binary ingress
// types. Reservations are durable; this gate is never held during I/O.
internal static class IngressAdmission
{
    private const int AdmissionLock = 1279872086;
    private const int MaxUploading = 2;

    internal static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid owner, CancellationToken ct)
    {
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, tx))
        {
            gate.Parameters.AddWithValue("key", AdmissionLock);
            await gate.ExecuteNonQueryAsync(ct);
        }
        await using var active = new NpgsqlCommand(
            "SELECT id FROM players WHERE id=@owner AND active FOR SHARE", connection, tx);
        active.Parameters.AddWithValue("owner", owner);
        if (await active.ExecuteScalarAsync(ct) is not Guid) throw new UnauthorizedAccessException();
    }

    // Call under LockAsync, before inserting any new uploading state.
    internal static async Task<bool> HasUploadSlotAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid owner, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*), count(*) FILTER (WHERE owner_id=@owner)
            FROM (
                SELECT owner_id FROM publication_jobs WHERE state='uploading'
                UNION ALL
                SELECT player_id AS owner_id FROM attempts WHERE state='uploading'
            ) uploading
            """, connection, tx);
        command.Parameters.AddWithValue("owner", owner);
        await using var row = await command.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) && row.GetInt64(0) < MaxUploading && row.GetInt64(1) == 0;
    }
}
