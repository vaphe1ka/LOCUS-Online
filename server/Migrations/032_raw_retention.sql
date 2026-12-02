-- Separate failed raw object retention from immutable terminal receipts.
ALTER TABLE publication_jobs ADD COLUMN raw_released_at timestamptz;
ALTER TABLE publication_jobs ADD CONSTRAINT publication_raw_release_terminal
    CHECK (raw_released_at IS NULL OR (state IN ('failed','rejected') AND raw_released_at>=finished_at));

ALTER TABLE attempts ADD COLUMN terminal_failure_at timestamptz;
ALTER TABLE attempts ADD COLUMN raw_released_at timestamptz;
-- Old failures have no exact transition timestamp; start grace at migration.
UPDATE attempts SET terminal_failure_at=now() WHERE state IN ('failed','rejected');
CREATE FUNCTION stamp_attempt_terminal_failure() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.state IN ('failed','rejected') THEN
        IF TG_OP='INSERT' THEN
            NEW.terminal_failure_at=now();
        ELSIF OLD.state NOT IN ('failed','rejected') THEN
            NEW.terminal_failure_at=now();
        END IF;
    ELSE
        NEW.terminal_failure_at=NULL;
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER attempt_terminal_failure BEFORE INSERT OR UPDATE OF state ON attempts
FOR EACH ROW EXECUTE FUNCTION stamp_attempt_terminal_failure();
ALTER TABLE attempts ADD CONSTRAINT attempt_failure_stamp
    CHECK ((state IN ('failed','rejected')) = (terminal_failure_at IS NOT NULL));
ALTER TABLE attempts ADD CONSTRAINT attempt_raw_release_terminal
    CHECK (raw_released_at IS NULL OR (state IN ('failed','rejected') AND replay_sha256 IS NOT NULL
        AND raw_released_at>=terminal_failure_at));

DROP INDEX publication_jobs_http_raw_retained;
CREATE INDEX publication_jobs_http_raw_retained ON publication_jobs(owner_id)
    INCLUDE (archive_bytes) WHERE http_ingress AND state<>'succeeded' AND raw_released_at IS NULL;
DROP INDEX attempts_unverified_replay_retained;
CREATE INDEX attempts_unverified_replay_retained ON attempts(player_id)
    INCLUDE (state,replay_bytes) WHERE issued_at IS NOT NULL
        AND replay_sha256 IS NOT NULL AND state<>'verified' AND raw_released_at IS NULL;
CREATE INDEX publication_raw_release_due ON publication_jobs(finished_at,id)
    WHERE state IN ('failed','rejected') AND raw_released_at IS NULL;
CREATE INDEX attempt_raw_release_due ON attempts(terminal_failure_at,id)
    WHERE state IN ('failed','rejected') AND replay_sha256 IS NOT NULL AND raw_released_at IS NULL;
CREATE INDEX publication_retry_expiry ON publication_jobs(created_at,id) WHERE state='retryable';
CREATE INDEX attempt_retry_expiry ON attempts(expires_at,id) WHERE state='retryable';
