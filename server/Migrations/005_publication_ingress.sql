-- Reserve quota before reading an untrusted HTTP body. Only a verified,
-- durably committed archive can transition from uploading to queued.
ALTER TABLE publication_jobs DROP CONSTRAINT publication_jobs_state_check;
ALTER TABLE publication_jobs ADD CONSTRAINT publication_jobs_state_check
    CHECK (state IN ('uploading','queued','running','succeeded','rejected','failed'));
ALTER TABLE publication_jobs ADD COLUMN http_ingress boolean NOT NULL DEFAULT false;
ALTER TABLE publication_jobs ADD CONSTRAINT publication_jobs_uploading_check
    CHECK (state <> 'uploading' OR (http_ingress AND runs=0));
DROP INDEX publication_jobs_owner_pending;
CREATE INDEX publication_jobs_owner_pending ON publication_jobs(owner_id)
    WHERE state IN ('uploading','queued','running');
CREATE INDEX publication_jobs_http_owner ON publication_jobs(owner_id) WHERE http_ingress;
