-- Terminal unused attempts retain their idempotency key and never become playable again.
ALTER TABLE attempts DROP CONSTRAINT attempts_lifecycle;
ALTER TABLE attempts ADD CONSTRAINT attempts_lifecycle CHECK (
    (state='legacy' AND issued_at IS NULL AND expires_at IS NULL
        AND difficulty_version IS NULL AND performance_version IS NULL
        AND replay_key IS NOT NULL AND replay_sha256 IS NOT NULL AND received_at IS NOT NULL
        AND replay_bytes IS NULL AND upload_runs=0)
    OR
    (state IN ('issued','abandoned','uploading','retryable','queued','running','verified','rejected','failed')
        AND issued_at IS NOT NULL AND expires_at IS NOT NULL AND expires_at > issued_at
        AND difficulty_version IS NOT NULL AND difficulty_version > 0
        AND performance_version IS NOT NULL AND performance_version > 0
        AND ((state IN ('issued','abandoned') AND replay_key IS NULL AND replay_sha256 IS NULL
                 AND replay_bytes IS NULL AND received_at IS NULL AND upload_runs=0)
            OR (state NOT IN ('issued','abandoned') AND replay_sha256 IS NOT NULL AND replay_key IS NOT NULL
                AND replay_key='sha256/'||replay_sha256 AND replay_bytes IS NOT NULL
                AND upload_runs>0
                AND (state='failed' OR ((state IN ('uploading','retryable')) = (received_at IS NULL))))))
);
ALTER TABLE attempts ADD CONSTRAINT attempts_abandoned_unverified
    CHECK (state<>'abandoned' OR verification_runs=0);
CREATE INDEX attempts_recent_issued ON attempts(issued_at,player_id) WHERE issued_at IS NOT NULL;
CREATE INDEX attempts_retained_replay ON attempts(player_id) WHERE replay_sha256 IS NOT NULL AND issued_at IS NOT NULL;
CREATE INDEX attempts_unsubmitted ON attempts(expires_at,player_id) WHERE state='issued';
