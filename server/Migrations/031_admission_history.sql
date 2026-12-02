-- Separate bounded recent admission and unfinished/raw retention from
-- immutable successful publication and verified replay history.
-- No data is deleted or reinterpreted.
CREATE INDEX publication_jobs_http_recent ON publication_jobs(created_at,owner_id)
    WHERE http_ingress;
CREATE INDEX publication_jobs_http_raw_retained ON publication_jobs(owner_id)
    INCLUDE (archive_bytes) WHERE http_ingress AND state<>'succeeded';
CREATE INDEX attempts_unverified_replay_retained ON attempts(player_id)
    INCLUDE (state,replay_bytes) WHERE issued_at IS NOT NULL
        AND replay_sha256 IS NOT NULL AND state<>'verified';
