using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Locus.Server;

internal static class Database
{
    private sealed record Migration(int Version, string Sql, string Checksum);
    // Append-only manifest: never edit an already applied migration.
    private static readonly Migration[] Migrations =
    [
        Load(1, "001_initial.sql"),
        Load(2, "002_player_identities.sql"),
        Load(3, "003_map_publications.sql"),
        Load(4, "004_publication_jobs.sql"),
        Load(5, "005_publication_ingress.sql"),
        Load(6, "006_server_attempts.sql"),
        Load(7, "007_verified_replays.sql"),
        Load(8, "008_replay_upload_retries.sql"),
        Load(9, "009_global_ranking.sql"),
        Load(10, "010_performance_v2.sql"),
        Load(11, "011_publication_upload_retries.sql"),
        Load(12, "012_publication_precondition.sql"),
        Load(13, "013_competition_identity.sql"),
        Load(14, "014_publication_archive_reuse.sql"),
        Load(15, "015_set_visibility.sql"),
        Load(16, "016_difficulty_removal.sql"),
        Load(17, "017_attempt_abandonment.sql"),
        Load(18, "018_attempt_tombstones.sql"),
        Load(19, "019_performance_v3.sql"),
        Load(20, "020_catalog_metadata.sql"),
        Load(21, "021_performance_v4.sql"),
        Load(22, "022_publication_thumbnails.sql"),
        Load(23, "023_score_board_visibility.sql"),
        Load(24, "024_incremental_global_ranking.sql"),
        Load(25, "025_score_recalculation.sql"),
        Load(26, "026_moderation_capabilities.sql"),
        Load(27, "027_competition_reviews.sql"),
        Load(28, "028_moderation_holds.sql"),
        Load(29, "029_reports.sql"),
        Load(30, "030_account_moderation.sql"),
        Load(31, "031_admission_history.sql"),
        Load(32, "032_raw_retention.sql"),
        Load(33, "033_queue_timing.sql"),
        Load(34, "034_account_invitations.sql"),
        Load(35, "035_publication_rights.sql"),
        Load(36, "036_privacy_requests.sql"),
        Load(37, "037_worker_daemon_binding.sql")
    ];
    internal static int SchemaVersion => Migrations[^1].Version;

    private static Migration Load(int version, string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(
            $"Locus.Server.Migrations.{name}")
            ?? throw new InvalidOperationException("Migration resource missing.");
        using var reader = new StreamReader(stream);
        // Stable across Git checkout line-ending policies; v1 Linux checksum is unchanged.
        var sql = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
        var checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
        return new(version, sql, checksum);
    }

    internal static NpgsqlDataSource Connect(string? connectionString) =>
        NpgsqlDataSource.Create(!string.IsNullOrWhiteSpace(connectionString)
            ? connectionString : throw new InvalidOperationException("ConnectionStrings__Locus is required."));

    // Returns the length of a valid prefix; rejects gaps, unknown versions,
    // and altered SQL before executing any pending migration.
    private static async Task<int> AppliedCountAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var rows = await command.ExecuteReaderAsync(ct);
        var applied = 0;
        while (await rows.ReadAsync(ct))
        {
            if (applied >= Migrations.Length ||
                rows.GetInt32(0) != Migrations[applied].Version ||
                !string.Equals(rows.GetString(1), Migrations[applied].Checksum, StringComparison.Ordinal))
                return -1;
            applied++;
        }
        return applied;
    }

    // Explicit operator command. One advisory lock and one transaction protect
    // both validation and application; failures roll back all pending changes.
    internal static async Task MigrateAsync(NpgsqlDataSource source, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        async Task Execute(string statement)
        {
            await using var command = new NpgsqlCommand(statement, connection, tx);
            await command.ExecuteNonQueryAsync(ct);
        }
        await Execute("SELECT pg_advisory_xact_lock(1279872085)");
        await Execute("""
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version integer PRIMARY KEY,
                checksum text NOT NULL,
                applied_at timestamptz NOT NULL DEFAULT now()
            )
            """);
        await using var current = new NpgsqlCommand(
            "SELECT version, checksum FROM schema_migrations ORDER BY version", connection, tx);
        var applied = await AppliedCountAsync(current, ct);
        if (applied < 0)
            throw new InvalidOperationException("Database migration history does not match this build.");

        for (var i = applied; i < Migrations.Length; i++)
        {
            var migration = Migrations[i];
            await Execute(migration.Sql);
            await using var insert = new NpgsqlCommand(
                "INSERT INTO schema_migrations(version, checksum) VALUES (@version, @checksum)", connection, tx);
            insert.Parameters.AddWithValue("version", migration.Version);
            insert.Parameters.AddWithValue("checksum", migration.Checksum);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    // Startup-only guard for restricted deployments. A runtime login may
    // mutate game rows, but must not own schema objects, inherit roles,
    // modify the migration ledger, create schemas or bypass permissions.
    internal static async Task RequireRestrictedRuntimeAsync(NpgsqlDataSource source,CancellationToken ct)
    {
        if(!await ReadyAsync(source,ct))throw new InvalidOperationException("Database schema not ready.");
        await using var q=source.CreateCommand("""
            SELECT current_user=session_user AND current_schema()='public'
                AND NOT (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls)
                AND NOT EXISTS(SELECT 1 FROM pg_auth_members WHERE member=r.oid)
                AND NOT EXISTS(SELECT 1 FROM pg_database WHERE datname=current_database() AND datdba=r.oid)
                AND NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspowner=r.oid)
                AND NOT EXISTS(SELECT 1 FROM pg_class WHERE relowner=r.oid)
                AND NOT EXISTS(SELECT 1 FROM pg_proc WHERE proowner=r.oid)
                AND NOT has_database_privilege(current_database(),'CREATE,TEMP')
                AND NOT EXISTS(SELECT 1 FROM pg_namespace n WHERE has_schema_privilege(n.oid,'CREATE'))
                AND NOT has_table_privilege('public.schema_migrations','DELETE,TRUNCATE,TRIGGER')
                AND NOT has_any_column_privilege('public.schema_migrations','INSERT,UPDATE,REFERENCES')
                AND NOT EXISTS(
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname='public' AND c.relkind IN ('r','p')
                      AND (has_table_privilege(c.oid,'TRUNCATE,REFERENCES,TRIGGER')
                        OR has_table_privilege(c.oid,'SELECT WITH GRANT OPTION,DELETE WITH GRANT OPTION')
                        OR has_any_column_privilege(c.oid,'SELECT WITH GRANT OPTION,INSERT WITH GRANT OPTION,UPDATE WITH GRANT OPTION,REFERENCES')))
            FROM pg_roles r WHERE r.rolname=current_user
            """);
        if(await q.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Restricted runtime database login required.");
    }

    // Opt-in deployment boundary: the HTTP login cannot touch the daemon
    // fence, and the worker login cannot read private account/role data.
    // Check effective privileges (including PUBLIC and column grants), not
    // role names or only the direct grants installed by our SQL script.
    internal static async Task RequireSeparatedRuntimeAsync(NpgsqlDataSource source,bool scheduler,CancellationToken ct)
    {
        await RequireRestrictedRuntimeAsync(source,ct);
        await using var q=source.CreateCommand("""
            SELECT NOT EXISTS (
                SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                WHERE n.nspname='public' AND c.relname IN
                    ('score_recalculation_generations','score_recalculation_values','score_recalculation_active')
                AND (has_any_column_privilege(c.oid,'INSERT,UPDATE,REFERENCES')
                    OR has_table_privilege(c.oid,'DELETE,TRUNCATE,TRIGGER')))
            AND NOT EXISTS (
                SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                WHERE n.nspname='public' AND c.relname IN ('set_visibility_audit','difficulty_removal_audit')
                AND (has_any_column_privilege(c.oid,'UPDATE,REFERENCES')
                    OR has_table_privilege(c.oid,'DELETE,TRUNCATE,TRIGGER')))
            AND NOT has_table_privilege('public.verified_scores','DELETE,TRUNCATE,TRIGGER')
            AND NOT EXISTS (
                SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                WHERE n.nspname='public' AND c.relname IN
                    ('map_publications','map_publication_files','difficulties','revisions','song_sets')
                AND (has_table_privilege(c.oid,'DELETE,TRUNCATE,TRIGGER')
                    OR (NOT @scheduler AND has_any_column_privilege(c.oid,'INSERT,REFERENCES'))))
            AND NOT EXISTS (
                SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                JOIN pg_attribute a ON a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped
                WHERE n.nspname='public' AND c.relname IN
                    ('map_publications','map_publication_files','difficulties','revisions','song_sets')
                AND has_column_privilege(c.oid,a.attnum,'UPDATE')
                AND NOT CASE c.relname
                    WHEN 'map_publications' THEN @scheduler AND a.attname='thumbnail_sha256'
                    WHEN 'difficulties' THEN @scheduler AND a.attname='authoring_id'
                    WHEN 'revisions' THEN a.attname IN ('publication','ranked','is_current')
                        OR (NOT @scheduler AND a.attname IN ('withdrawn_by_set','current_before_withdrawal'))
                    WHEN 'song_sets' THEN CASE WHEN @scheduler
                        THEN a.attname IN ('authoring_id','title','artist','mapper','tags')
                        ELSE a.attname IN ('visibility','visibility_version','held_from') END
                    ELSE false END)
            AND NOT has_any_column_privilege('public.attempt_tombstones','UPDATE,REFERENCES')
            AND NOT has_table_privilege('public.attempt_tombstones','DELETE,TRUNCATE,TRIGGER')
            AND CASE WHEN @scheduler THEN
                has_table_privilege('public.worker_daemon_binding','SELECT')
                AND has_column_privilege('public.worker_daemon_binding','mode','UPDATE')
                AND NOT has_column_privilege('public.worker_daemon_binding','singleton','UPDATE')
                AND NOT has_any_column_privilege('public.worker_daemon_binding','INSERT,REFERENCES,UPDATE WITH GRANT OPTION')
                AND NOT has_table_privilege('public.worker_daemon_binding','DELETE,TRUNCATE,TRIGGER,SELECT WITH GRANT OPTION')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname='public' AND c.relname IN
                        ('player_identities','account_invitations','privacy_requests','player_capabilities','player_reports')
                    AND (has_any_column_privilege(c.oid,'SELECT,INSERT,UPDATE,REFERENCES')
                        OR has_table_privilege(c.oid,'DELETE,TRUNCATE,TRIGGER')))
                AND NOT has_sequence_privilege('public.privacy_requests_sequence_seq','SELECT,USAGE,UPDATE')
                AND has_table_privilege('public.moderation_audit','INSERT')
                AND NOT has_any_column_privilege('public.moderation_audit','SELECT,UPDATE,REFERENCES')
                AND NOT has_table_privilege('public.moderation_audit','DELETE,TRUNCATE,TRIGGER')
                AND has_sequence_privilege('public.moderation_audit_id_seq','USAGE')
                AND NOT has_sequence_privilege('public.moderation_audit_id_seq','SELECT,UPDATE')
                AND NOT has_any_column_privilege('public.attempt_tombstones','INSERT')
                AND has_table_privilege('public.verified_scores','INSERT')
                AND NOT has_any_column_privilege('public.verified_scores','UPDATE,REFERENCES')
            ELSE
                NOT has_any_column_privilege('public.worker_daemon_binding','SELECT,INSERT,UPDATE,REFERENCES')
                AND NOT has_table_privilege('public.players','DELETE,TRUNCATE,TRIGGER')
                AND NOT has_table_privilege('public.player_identities','DELETE,TRUNCATE,TRIGGER')
                AND NOT has_table_privilege('public.player_reports','DELETE,TRUNCATE,TRIGGER')
                AND NOT has_any_column_privilege('public.player_identities','UPDATE,REFERENCES')
                AND NOT has_any_column_privilege('public.player_capabilities','UPDATE,REFERENCES')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    JOIN pg_attribute a ON a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped
                    WHERE n.nspname='public' AND c.relname IN
                        ('players','player_identities','player_capabilities','player_reports','attempt_tombstones')
                    AND ((has_column_privilege(c.oid,a.attnum,'INSERT') AND NOT CASE c.relname
                        WHEN 'players' THEN a.attname IN ('id','display_name','normalized_name')
                        WHEN 'player_identities' THEN a.attname IN ('issuer','subject','player_id')
                        WHEN 'player_capabilities' THEN a.attname IN ('player_id','capability')
                        WHEN 'player_reports' THEN a.attname IN ('id','reporter_id','request_id','target','target_id','reason','evidence')
                        WHEN 'attempt_tombstones' THEN a.attname IN ('player_id','request_id','revision_id','rate_percent','mod_flags')
                        ELSE false END)
                        OR (has_column_privilege(c.oid,a.attnum,'UPDATE') AND NOT CASE c.relname
                            WHEN 'players' THEN a.attname IN ('active','suspension_reason')
                            WHEN 'player_reports' THEN a.attname IN ('state','version','appealed','changed_at')
                            ELSE false END)))
                AND NOT has_any_column_privilege('public.verified_scores','INSERT,REFERENCES')
                AND has_column_privilege('public.verified_scores','board_approved','UPDATE')
                AND has_column_privilege('public.verified_scores','rank_approved','UPDATE')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_attribute a
                    WHERE a.attrelid='public.verified_scores'::regclass
                        AND a.attnum>0 AND NOT a.attisdropped
                        AND a.attname NOT IN ('board_approved','rank_approved')
                        AND has_column_privilege(a.attrelid,a.attnum,'UPDATE'))
                AND NOT has_table_privilege('public.worker_daemon_binding','DELETE,TRUNCATE,TRIGGER')
                AND NOT has_any_column_privilege('public.moderation_audit','UPDATE,REFERENCES')
                AND NOT has_table_privilege('public.moderation_audit','DELETE,TRUNCATE,TRIGGER')
                AND NOT has_any_column_privilege('public.privacy_requests','UPDATE,REFERENCES')
                AND NOT has_table_privilege('public.privacy_requests','DELETE,TRUNCATE,TRIGGER')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_attribute a
                    WHERE a.attrelid='public.privacy_requests'::regclass
                        AND a.attnum>0 AND NOT a.attisdropped
                        AND a.attname NOT IN ('id','player_id','kind','version')
                        AND has_column_privilege(a.attrelid,a.attnum,'INSERT'))
                AND NOT has_any_column_privilege('public.account_invitations','INSERT,REFERENCES')
                AND NOT has_table_privilege('public.account_invitations','DELETE,TRUNCATE,TRIGGER')
                AND NOT EXISTS (
                    SELECT 1 FROM pg_attribute a
                    WHERE a.attrelid='public.account_invitations'::regclass
                        AND a.attnum>0 AND NOT a.attisdropped
                        AND a.attname NOT IN ('player_id','consumed_at')
                        AND has_column_privilege(a.attrelid,a.attnum,'UPDATE'))
            END
            """);
        q.Parameters.AddWithValue("scheduler",scheduler);
        if(await q.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("Separated runtime database privileges required.");
    }

    internal static async Task<bool> ReadyAsync(NpgsqlDataSource source, CancellationToken ct)
    {
        await using var command = source.CreateCommand(
            "SELECT version, checksum FROM schema_migrations ORDER BY version");
        return await AppliedCountAsync(command, ct) == Migrations.Length;
    }
}
