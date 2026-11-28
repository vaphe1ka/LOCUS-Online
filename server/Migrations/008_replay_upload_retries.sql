-- Preserve all old terminal results. Existing reserved uploads count as one run.
ALTER TABLE attempts ADD COLUMN upload_runs integer NOT NULL DEFAULT 0
    CHECK (upload_runs BETWEEN 0 AND 3);
UPDATE attempts SET upload_runs=1 WHERE issued_at IS NOT NULL AND replay_sha256 IS NOT NULL;

ALTER TABLE attempts DROP CONSTRAINT attempts_lifecycle;
ALTER TABLE attempts ADD CONSTRAINT attempts_lifecycle CHECK (
    (state='legacy' AND issued_at IS NULL AND expires_at IS NULL
        AND difficulty_version IS NULL AND performance_version IS NULL
        AND replay_key IS NOT NULL AND replay_sha256 IS NOT NULL AND received_at IS NOT NULL
        AND replay_bytes IS NULL AND upload_runs=0)
    OR
    (state IN ('issued','uploading','retryable','queued','running','verified','rejected','failed')
        AND issued_at IS NOT NULL AND expires_at IS NOT NULL AND expires_at > issued_at
        AND difficulty_version IS NOT NULL AND difficulty_version > 0
        AND performance_version IS NOT NULL AND performance_version > 0
        AND ((state='issued' AND replay_key IS NULL AND replay_sha256 IS NULL
                 AND replay_bytes IS NULL AND received_at IS NULL AND upload_runs=0)
            OR (state<>'issued' AND replay_sha256 IS NOT NULL AND replay_key IS NOT NULL
                AND replay_key='sha256/'||replay_sha256 AND replay_bytes IS NOT NULL
                AND upload_runs>0
                AND (state='failed' OR ((state IN ('uploading','retryable')) = (received_at IS NULL))))))
);
ALTER TABLE attempts ADD CONSTRAINT attempts_upload_retry
    CHECK (state<>'retryable' OR (upload_runs BETWEEN 1 AND 2 AND verification_runs=0));
ALTER TABLE attempts ADD CONSTRAINT attempts_upload_unverified
    CHECK (state NOT IN ('issued','uploading','retryable') OR verification_runs=0);
