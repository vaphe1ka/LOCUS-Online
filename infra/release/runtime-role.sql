-- Apply as the trusted database/schema owner, AFTER migration, in a
-- dedicated LOCUS database. The login must already exist and have no
-- role memberships. No password is accepted or stored by this script.
-- psql -X -v ON_ERROR_STOP=1 -v runtime_role=locus_api -f runtime-role.sql
\set ON_ERROR_STOP on
BEGIN;
SELECT set_config('locus.runtime_role', :'runtime_role', true);
DO $grant$
DECLARE
    runtime_name text := current_setting('locus.runtime_role');
    runtime_oid oid;
    rel record;
BEGIN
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
    -- Current schema only. Reapply explicitly after each migration; views
    -- are read-only and the append-only checksum manifest is read-only.
    FOR rel IN SELECT c.relname,c.relkind FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
        WHERE n.nspname='public' AND c.relkind IN ('r','p','v','m','S')
    LOOP
        IF rel.relkind='S' THEN
            EXECUTE format('GRANT USAGE, SELECT ON SEQUENCE public.%I TO %I',rel.relname,runtime_name);
        ELSIF rel.relkind IN ('r','p') AND rel.relname<>'schema_migrations' THEN
            EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE public.%I TO %I',rel.relname,runtime_name);
        ELSE
            EXECUTE format('GRANT SELECT ON TABLE public.%I TO %I',rel.relname,runtime_name);
        END IF;
    END LOOP;
END $grant$;
COMMIT;
