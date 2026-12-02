using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace Locus.Server;

// Local operator metadata export. Explicit columns prevent a future
// credentials/internal-evidence column from silently entering an export.
// Provider data, attachments/raw blobs, third-party reports and internal
// moderation notes require a separate human-reviewed disposition.
internal static class PrivacyExport
{
    private const int MaxRows=100000;
    private const long MaxBytes=64L*1024*1024;
    private const int MaxRowChars=65536;

    private static readonly (string Name,string Query)[] Sections=
    [
        ("players","SELECT id,display_name,active,created_at FROM players WHERE id=@owner"),
        ("linkedIdentities","SELECT issuer,subject,created_at FROM player_identities WHERE player_id=@owner ORDER BY issuer"),
        ("invitations","SELECT issuer,subject,display_name,issued_at,expires_at,consumed_at FROM account_invitations WHERE player_id=@owner"),
        ("capabilities","SELECT capability,granted_at FROM player_capabilities WHERE player_id=@owner ORDER BY capability"),
        ("songSets","SELECT id,authoring_id,title,artist,mapper,tags,visibility,visibility_version FROM song_sets WHERE owner_id=@owner ORDER BY id"),
        ("publications","""
            SELECT p.id,p.set_id,p.archive_sha256,p.archive_bytes,p.title,p.artist,p.published_at,p.difficulty_version
            FROM map_publications p JOIN song_sets s ON s.id=p.set_id WHERE s.owner_id=@owner ORDER BY p.id
            """),
        ("revisions","""
            SELECT r.id,r.difficulty_id,d.authoring_id,d.set_id,r.title,r.gameplay_sha256,r.chart_sha256,
                r.audio_sha256,r.audio_duration_ms,r.difficulty_version,r.stars,r.key_presses,r.publication,
                r.ranked,r.is_current,r.published_at,r.package_publication_id,r.competition_id
            FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id JOIN song_sets s ON s.id=d.set_id
            WHERE s.owner_id=@owner ORDER BY r.id
            """),
        ("publicationRequests","""
            SELECT id,request_id,archive_sha256,archive_bytes,state,runs,publication_id,created_at,finished_at,
                upload_runs,expected_set_id,expected_base_publication_id,failure_code,rights_version,raw_released_at
            FROM publication_jobs WHERE owner_id=@owner ORDER BY id
            """),
        ("attempts","""
            SELECT id,revision_id,idempotency_key,rate_percent,mod_flags,mod_seed,judgement_version,
                replay_sha256,replay_bytes,received_at,state,issued_at,expires_at,difficulty_version,
                performance_version,raw_released_at
            FROM attempts WHERE player_id=@owner ORDER BY id
            """),
        ("verifiedScores","""
            SELECT v.attempt_id,v.perfect,v.good,v.bad,v.miss,v.max_combo,v.accuracy_percent,v.pp,v.stars,
                v.difficulty_version,v.performance_version,v.rank_approved,v.board_approved,v.verified_at
            FROM attempts a JOIN verified_scores v ON v.attempt_id=a.id WHERE a.player_id=@owner ORDER BY a.id
            """),
        ("effectiveScores","""
            SELECT a.id AS attempt_id,v.pp,v.stars,v.difficulty_version,v.performance_version
            FROM attempts a JOIN effective_verified_scores v ON v.attempt_id=a.id
            WHERE a.player_id=@owner ORDER BY a.id
            """),
        ("ranking","SELECT ranked_difficulties,total_pp FROM global_ranking_v1 WHERE player_id=@owner"),
        ("reportsAuthored","""
            SELECT id,request_id,target,target_id,reason,state,version,appealed,created_at,changed_at
            FROM player_reports WHERE reporter_id=@owner ORDER BY id
            """),
        ("privacyRequests","""
            SELECT id,kind,version,state,created_at,resolved_at
            FROM privacy_requests WHERE player_id=@owner ORDER BY sequence
            """)
    ];

    internal static async Task<int> WriteAsync(NpgsqlDataSource db,Guid request,string output,CancellationToken ct)
    {
        if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException("Private metadata export requires Linux.");
        if(request==Guid.Empty||!Path.IsPathFullyQualified(output)||Path.GetFullPath(output)!=output||
            Path.GetExtension(output)!=".json")
            throw new ArgumentException("Expected a new absolute JSON output path.");
        var parent=WorkerContainer.SafePath(Path.GetDirectoryName(output)!,true);
        LinuxPrivateFiles.RequirePrivateDirectory(parent);
        using var lease=LinuxPrivateFiles.LockDirectory(parent);
        // Never replace a previous export or follow a target link.
        if(File.Exists(output)||Directory.Exists(output))throw new IOException("Export target exists.");
        var temporary=Path.Combine(parent,".privacy-export-"+Guid.NewGuid().ToString("N")+".tmp");
        bool owned=false;
        try
        {
            await using var c=await db.OpenConnectionAsync(ct);
            await using var tx=await c.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
            await using(var readOnly=new NpgsqlCommand("SET TRANSACTION READ ONLY",c,tx))
                await readOnly.ExecuteNonQueryAsync(ct);
            Guid owner;
            DateTime snapshot;
            await using(var q=new NpgsqlCommand("""
                SELECT player_id,transaction_timestamp() FROM privacy_requests
                WHERE id=@id AND kind='export' AND state='pending'
                """,c,tx))
            {
                q.Parameters.AddWithValue("id",request);
                await using var row=await q.ExecuteReaderAsync(ct);
                if(!await row.ReadAsync(ct))throw new InvalidOperationException("No pending export request.");
                owner=row.GetGuid(0);snapshot=row.GetDateTime(1);
            }
            int total=0;
            long bytes;
            string sha;
            using(var file=new FileStream(temporary,new FileStreamOptions{
                Mode=FileMode.CreateNew,Access=FileAccess.ReadWrite,Share=FileShare.None,
                UnixCreateMode=LinuxPrivateFiles.PendingMode,BufferSize=65536}))
            {
                owned=true;
                using(var writer=new Utf8JsonWriter(file))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("formatVersion",1);
                    writer.WriteString("scope","LOCUS game database metadata; operator review required");
                    writer.WriteString("requestId",request);
                    writer.WriteString("playerId",owner);
                    writer.WriteString("snapshotUtc",snapshot);
                    foreach(var (name,query) in Sections)
                    {
                        writer.WritePropertyName(name);writer.WriteStartArray();
                        // Limit each section at the remaining aggregate
                        // budget + one, so excess rows are detected, not hidden.
                        await using var q=new NpgsqlCommand(
                            $"SELECT row_to_json(t)::text FROM ({query} LIMIT @limit) t",c,tx);
                        q.Parameters.AddWithValue("owner",owner);
                        q.Parameters.AddWithValue("limit",MaxRows-total+1);
                        await using var rows=await q.ExecuteReaderAsync(ct);
                        while(await rows.ReadAsync(ct))
                        {
                            ct.ThrowIfCancellationRequested();
                            var json=rows.GetString(0);
                            if(++total>MaxRows||json.Length>MaxRowChars)
                                throw new IOException("Export exceeds review budget.");
                            writer.WriteRawValue(json);
                            if(writer.BytesCommitted+writer.BytesPending>MaxBytes)
                                throw new IOException("Export exceeds review budget.");
                            if((total&255)==0)writer.Flush();
                        }
                        writer.WriteEndArray();
                    }
                    writer.WriteEndObject();writer.Flush();
                }
                bytes=file.Length;
                if(bytes<=0||bytes>MaxBytes)throw new IOException("Export exceeds review budget.");
                file.Flush(flushToDisk:true);
                file.Position=0;
                sha=Convert.ToHexString(await SHA256.HashDataAsync(file,ct)).ToLowerInvariant();
            }
            await tx.CommitAsync(ct);
            if(!LinuxPrivateFiles.Publish(temporary,output))throw new IOException("Export target exists.");
            owned=false;
            LinuxPrivateFiles.SyncDirectory(parent);
            WorkerProcess.Write(new{requestId=request,rows=total,bytes,sha256=sha,formatVersion=1});
            return 0;
        }
        finally
        {
            if(owned)File.Delete(temporary);
        }
    }
}
