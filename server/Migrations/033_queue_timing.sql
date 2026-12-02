-- New transitions have exact queue/claim timestamps. Do not invent timing
-- for already queued/running jobs; NULL means the pre-migration age is unknown.
ALTER TABLE publication_jobs ADD COLUMN queued_at timestamptz;
ALTER TABLE publication_jobs ADD COLUMN running_at timestamptz;
ALTER TABLE attempts ADD COLUMN queued_at timestamptz;
ALTER TABLE attempts ADD COLUMN running_at timestamptz;
CREATE FUNCTION stamp_job_queue_clock() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE changed boolean;
BEGIN
    IF TG_OP='INSERT' THEN
        changed=true;
    ELSE
        changed=NEW.state IS DISTINCT FROM OLD.state;
    END IF;
    IF changed AND NEW.state='queued' THEN
        NEW.queued_at=clock_timestamp();
        NEW.running_at=NULL;
    ELSIF changed AND NEW.state='running' THEN
        NEW.running_at=clock_timestamp();
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER publication_queue_clock BEFORE INSERT OR UPDATE OF state ON publication_jobs
FOR EACH ROW EXECUTE FUNCTION stamp_job_queue_clock();
CREATE TRIGGER replay_queue_clock BEFORE INSERT OR UPDATE OF state ON attempts
FOR EACH ROW EXECUTE FUNCTION stamp_job_queue_clock();
