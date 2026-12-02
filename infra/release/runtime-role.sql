-- Apply as the trusted database/schema owner, AFTER migration, in a
-- dedicated LOCUS database. The login must already exist and have no
-- role memberships. No password is accepted or stored by this script.
-- psql -X -v ON_ERROR_STOP=1 -v runtime_role=locus_api -f runtime-role.sql
\set ON_ERROR_STOP on
\if :{?runtime_profile}
\else
\set runtime_profile combined
\endif
BEGIN;
SELECT set_config('locus.runtime_role', :'runtime_role', true);
SELECT set_config('locus.runtime_profile', :'runtime_profile', true);
DO $grant$
DECLARE
    runtime_name text := current_setting('locus.runtime_role');
    profile text := current_setting('locus.runtime_profile');
    runtime_oid oid;
    rel record;
BEGIN
    IF profile NOT IN ('api','scheduler','combined') THEN
        RAISE EXCEPTION 'Unknown LOCUS runtime profile';
    END IF;
    SELECT oid INTO runtime_oid FROM pg_roles
    WHERE rolname=runtime_name AND rolcanlogin AND NOT rolsuper
      AND NOT rolcreatedb AND NOT rolcreaterole AND NOT rolreplication AND NOT rolbypassrls;
    IF runtime_oid IS NULL OR runtime_name=current_user
        OR EXISTS(SELECT 1 FROM pg_auth_members WHERE member=runtime_oid)
        OR EXISTS(SELECT 1 FROM pg_database WHERE datname=current_database() AND datdba=runtime_oid)
        OR EXISTS(SELECT 1 FROM pg_namespace WHERE nspowner=runtime_oid)
        OR EXISTS(SELECT 1 FROM pg_class WHERE relowner=runtime_oid)
        OR EXISTS(SELECT 1 FROM pg_proc WHERE proowner=runtime_oid)
        OR to_regclass('public.schema_migrations') IS NULL
    THEN RAISE EXCEPTION 'Expected dedicated unprivileged runtime login and migrated database'; END IF;

    -- Dedicated database only: deny runtime-created schemas/temp tables,
    -- and do not rely on the PostgreSQL version's default PUBLIC grants.
    EXECUTE format('REVOKE CREATE, TEMPORARY ON DATABASE %I FROM PUBLIC',current_database());
    EXECUTE format('REVOKE ALL ON DATABASE %I FROM %I',current_database(),runtime_name);
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO %I',current_database(),runtime_name);
    REVOKE CREATE ON SCHEMA public FROM PUBLIC;
    EXECUTE format('REVOKE ALL ON SCHEMA public FROM %I',runtime_name);
    EXECUTE format('GRANT USAGE ON SCHEMA public TO %I',runtime_name);
    EXECUTE format('REVOKE ALL ON ALL TABLES IN SCHEMA public FROM %I',runtime_name);
    EXECUTE format('REVOKE ALL ON ALL SEQUENCES IN SCHEMA public FROM %I',runtime_name);
    -- Table-level REVOKE does not clear separately granted column ACLs.
    FOR rel IN SELECT c.relname,a.attname FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
        JOIN pg_attribute a ON a.attrelid=c.oid
        WHERE n.nspname='public' AND c.relkind IN ('r','p','v','m')
            AND a.attnum>0 AND NOT a.attisdropped
    LOOP
        EXECUTE format('REVOKE ALL (%I) ON TABLE public.%I FROM %I',rel.attname,rel.relname,runtime_name);
    END LOOP;
    -- Current schema only. Reapply explicitly after each migration; views
    -- are read-only and the append-only checksum manifest is read-only.
    FOR rel IN SELECT c.relname,c.relkind FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
        WHERE n.nspname='public' AND c.relkind IN ('r','p','v','m','S')
    LOOP
        IF profile='api' AND rel.relname='worker_daemon_binding' THEN
            CONTINUE;
        ELSIF profile='scheduler' AND (rel.relname IN
            ('player_identities','account_invitations','privacy_requests','privacy_requests_sequence_seq',
             'player_capabilities','player_reports')) THEN
            CONTINUE;
        ELSIF profile='scheduler' AND rel.relname='moderation_audit' THEN
            -- Publication snapshot removal resets reviews and appends an audit.
            -- It never needs to read existing audit rows.
            EXECUTE format('GRANT INSERT ON TABLE public.moderation_audit TO %I',runtime_name);
        ELSIF profile='scheduler' AND rel.relname='moderation_audit_id_seq' THEN
            EXECUTE format('GRANT USAGE ON SEQUENCE public.moderation_audit_id_seq TO %I',runtime_name);
        ELSIF profile='api' AND rel.relname='player_identities' THEN
            EXECUTE format('GRANT SELECT, INSERT(issuer,subject,player_id) ON TABLE public.player_identities TO %I',runtime_name);
        ELSIF profile='api' AND rel.relname='player_capabilities' THEN
            EXECUTE format('GRANT SELECT, INSERT(player_id,capability), DELETE ON TABLE public.player_capabilities TO %I',runtime_name);
        ELSIF profile='api' AND rel.relname='players' THEN
            EXECUTE format('GRANT SELECT, INSERT(id,display_name,normalized_name), UPDATE(active,suspension_reason) ON TABLE public.players TO %I',runtime_name);
        ELSIF profile='api' AND rel.relname='player_reports' THEN
            EXECUTE format('GRANT SELECT, INSERT(id,reporter_id,request_id,target,target_id,reason,evidence), UPDATE(state,version,appealed,changed_at) ON TABLE public.player_reports TO %I',runtime_name);
        ELSIF profile IN ('api','scheduler') AND rel.relname='attempt_tombstones' THEN
            IF profile='api' THEN
                EXECUTE format('GRANT SELECT, INSERT(player_id,request_id,revision_id,rate_percent,mod_flags) ON TABLE public.attempt_tombstones TO %I',runtime_name);
            ELSE
                EXECUTE format('GRANT SELECT ON TABLE public.attempt_tombstones TO %I',runtime_name);
            END IF;
        ELSIF profile='api' AND rel.relname='moderation_audit' THEN
            EXECUTE format('GRANT SELECT, INSERT ON TABLE public.moderation_audit TO %I',runtime_name);
        ELSIF profile IN ('api','scheduler') AND rel.relname IN
            ('score_recalculation_generations','score_recalculation_values','score_recalculation_active') THEN
            EXECUTE format('GRANT SELECT ON TABLE public.%I TO %I',rel.relname,runtime_name);
        ELSIF profile='api' AND rel.relname IN ('map_publications','map_publication_files','difficulties') THEN
            EXECUTE format('GRANT SELECT ON TABLE public.%I TO %I',rel.relname,runtime_name);
        ELSIF profile='scheduler' AND rel.relname='map_publications' THEN
            EXECUTE format('GRANT SELECT, INSERT, UPDATE(thumbnail_sha256) ON TABLE public.map_publications TO %I',runtime_name);
        ELSIF profile='scheduler' AND rel.relname='map_publication_files' THEN
            EXECUTE format('GRANT SELECT, INSERT ON TABLE public.map_publication_files TO %I',runtime_name);
        ELSIF profile='scheduler' AND rel.relname='difficulties' THEN
            EXECUTE format('GRANT SELECT, INSERT, UPDATE(authoring_id) ON TABLE public.difficulties TO %I',runtime_name);
        ELSIF profile='api' AND rel.relname='revisions' THEN
            EXECUTE format('GRANT SELECT, UPDATE(publication,ranked,is_current,withdrawn_by_set,current_before_withdrawal) ON TABLE public.revisions TO %I',runtime_name);
        ELSIF profile='scheduler' AND rel.relname='revisions' THEN
            EXECUTE format('GRANT SELECT, INSERT, UPDATE(publication,ranked,is_current) ON TABLE public.revisions TO %I',runtime_name);
        ELSIF profile='api' AND rel.relname='song_sets' THEN
            EXECUTE format('GRANT SELECT, UPDATE(visibility,visibility_version,held_from) ON TABLE public.song_sets TO %I',runtime_name);
        ELSIF profile='scheduler' AND rel.relname='song_sets' THEN
            EXECUTE format('GRANT SELECT, INSERT, UPDATE(authoring_id,title,artist,mapper,tags) ON TABLE public.song_sets TO %I',runtime_name);
        ELSIF profile='api' AND rel.relname='verified_scores' THEN
            EXECUTE format('GRANT SELECT, UPDATE(board_approved,rank_approved) ON TABLE public.verified_scores TO %I',runtime_name);
        ELSIF profile='scheduler' AND rel.relname='verified_scores' THEN
            EXECUTE format('GRANT SELECT, INSERT ON TABLE public.verified_scores TO %I',runtime_name);
        ELSIF profile IN ('api','scheduler') AND rel.relname IN ('set_visibility_audit','difficulty_removal_audit') THEN
            EXECUTE format('GRANT SELECT, INSERT ON TABLE public.%I TO %I',rel.relname,runtime_name);
        ELSIF profile='api' AND rel.relname='privacy_requests' THEN
            -- Only new pending receipts; terminal decisions are operator-only.
            EXECUTE format('GRANT SELECT, INSERT(id,player_id,kind,version) ON TABLE public.privacy_requests TO %I',runtime_name);
        ELSIF profile='api' AND rel.relname='account_invitations' THEN
            -- HTTP may redeem existing invitations but cannot issue/revoke them.
            EXECUTE format('GRANT SELECT, UPDATE(player_id,consumed_at) ON TABLE public.account_invitations TO %I',runtime_name);
        ELSIF rel.relname='worker_daemon_binding' THEN
            EXECUTE format('GRANT SELECT, UPDATE(mode) ON TABLE public.worker_daemon_binding TO %I',runtime_name);
        ELSIF rel.relkind='S' THEN
            EXECUTE format('GRANT USAGE, SELECT ON SEQUENCE public.%I TO %I',rel.relname,runtime_name);
        ELSIF rel.relkind IN ('r','p') AND rel.relname<>'schema_migrations' THEN
            EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE public.%I TO %I',rel.relname,runtime_name);
        ELSE
            EXECUTE format('GRANT SELECT ON TABLE public.%I TO %I',rel.relname,runtime_name);
        END IF;
    END LOOP;
END $grant$;
COMMIT;
