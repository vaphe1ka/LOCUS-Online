-- Existing private fixture/legacy attempts already have replay references.
-- New server-issued attempts begin without one; no client score is accepted.
ALTER TABLE attempts ALTER COLUMN replay_key DROP NOT NULL;
ALTER TABLE attempts ALTER COLUMN replay_sha256 DROP NOT NULL;
ALTER TABLE attempts ALTER COLUMN received_at DROP NOT NULL;
ALTER TABLE attempts ADD COLUMN state text NOT NULL DEFAULT 'legacy';
ALTER TABLE attempts ALTER COLUMN state DROP DEFAULT;
ALTER TABLE attempts ADD COLUMN issued_at timestamptz;
ALTER TABLE attempts ADD COLUMN expires_at timestamptz;
ALTER TABLE attempts ADD COLUMN difficulty_version integer;
ALTER TABLE attempts ADD COLUMN performance_version integer;
ALTER TABLE attempts ADD COLUMN replay_bytes bigint CHECK (replay_bytes BETWEEN 1 AND 18000036);
ALTER TABLE attempts ADD CONSTRAINT attempts_lifecycle CHECK (
    (state='legacy' AND issued_at IS NULL AND expires_at IS NULL
        AND difficulty_version IS NULL AND performance_version IS NULL
        AND replay_key IS NOT NULL AND replay_sha256 IS NOT NULL AND received_at IS NOT NULL
        AND replay_bytes IS NULL)
    OR
    (state IN ('issued','uploading','queued','running','verified','rejected','failed')
        AND issued_at IS NOT NULL AND expires_at IS NOT NULL AND expires_at > issued_at
        AND difficulty_version IS NOT NULL AND difficulty_version > 0
        AND performance_version IS NOT NULL AND performance_version > 0
        AND ((state='issued' AND replay_key IS NULL AND replay_sha256 IS NULL
                 AND replay_bytes IS NULL AND received_at IS NULL)
            OR (state<>'issued' AND replay_sha256 IS NOT NULL AND replay_key IS NOT NULL
                AND replay_key='sha256/'||replay_sha256 AND replay_bytes IS NOT NULL
                AND (state='failed' OR ((state='uploading') = (received_at IS NULL))))))
);
CREATE INDEX attempts_owner_issued ON attempts(player_id, expires_at) WHERE issued_at IS NOT NULL;
CREATE INDEX attempts_pending_replay ON attempts(received_at,id) WHERE state='queued';
