-- Keep an interrupted upload's identity, but allow a bounded number of
-- new writers after the previous reservation has been conclusively closed.
ALTER TABLE publication_jobs DROP CONSTRAINT publication_jobs_state_check;
ALTER TABLE publication_jobs ADD CONSTRAINT publication_jobs_state_check
    CHECK (state IN ('uploading','retryable','queued','running','succeeded','rejected','failed'));
ALTER TABLE publication_jobs ADD COLUMN upload_runs integer NOT NULL DEFAULT 0;
UPDATE publication_jobs SET upload_runs=1 WHERE http_ingress;
ALTER TABLE publication_jobs ADD CONSTRAINT publication_jobs_upload_runs_check
    CHECK ((http_ingress AND upload_runs BETWEEN 1 AND 3) OR
           (NOT http_ingress AND upload_runs=0));
ALTER TABLE publication_jobs ADD CONSTRAINT publication_jobs_retryable_check
    CHECK (state <> 'retryable' OR (http_ingress AND runs=0 AND upload_runs<3));
