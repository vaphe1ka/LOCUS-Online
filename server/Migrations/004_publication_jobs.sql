-- Durable admission and execution state. Raw input is a blob, not a map.
CREATE TABLE publication_jobs (
    id uuid PRIMARY KEY,
    owner_id uuid NOT NULL REFERENCES players(id),
    request_id uuid NOT NULL,
    archive_sha256 text NOT NULL CHECK (archive_sha256 ~ '^[0-9a-f]{64}$'),
    archive_bytes bigint NOT NULL CHECK (archive_bytes BETWEEN 1 AND 335544320),
    sequence bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
    state text NOT NULL DEFAULT 'queued' CHECK (state IN ('queued','running','succeeded','rejected','failed')),
    runs integer NOT NULL DEFAULT 0 CHECK (runs BETWEEN 0 AND 3),
    publication_id uuid REFERENCES map_publications(id),
    created_at timestamptz NOT NULL DEFAULT now(),
    finished_at timestamptz,
    UNIQUE (owner_id, request_id),
    CHECK ((state = 'succeeded') = (publication_id IS NOT NULL)),
    CHECK ((state IN ('succeeded','rejected','failed')) = (finished_at IS NOT NULL)),
    CHECK (state <> 'running' OR runs > 0)
);
CREATE INDEX publication_jobs_pending ON publication_jobs(sequence) WHERE state='queued';
CREATE INDEX publication_jobs_owner_pending ON publication_jobs(owner_id) WHERE state IN ('queued','running');
-- A persistent fail-closed slot. A crashed scheduler cannot silently
-- release it while a container might still own the staging mount.
CREATE UNIQUE INDEX publication_jobs_one_running ON publication_jobs ((1)) WHERE state='running';
