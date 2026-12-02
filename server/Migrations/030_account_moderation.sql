ALTER TABLE players ADD COLUMN account_epoch bigint NOT NULL DEFAULT 0 CHECK(account_epoch>=0);
ALTER TABLE players ADD COLUMN suspension_reason text CHECK(char_length(suspension_reason) BETWEEN 1 AND 256);
ALTER TABLE attempts ADD COLUMN account_epoch bigint NOT NULL DEFAULT 0 CHECK(account_epoch>=0);
ALTER TABLE publication_jobs ADD COLUMN account_epoch bigint NOT NULL DEFAULT 0 CHECK(account_epoch>=0);
-- Increment on either transition; even a disable/re-enable between worker
-- start and finish invalidates the immutable operation's account generation.
CREATE FUNCTION advance_account_epoch() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.active IS DISTINCT FROM NEW.active THEN
        NEW.account_epoch=OLD.account_epoch+1;
        IF NEW.active THEN NEW.suspension_reason=NULL; END IF;
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER player_account_epoch BEFORE UPDATE OF active ON players
FOR EACH ROW EXECUTE FUNCTION advance_account_epoch();

CREATE FUNCTION bind_attempt_account_epoch() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    SELECT account_epoch INTO STRICT NEW.account_epoch FROM players WHERE id=NEW.player_id;
    RETURN NEW;
END $$;
CREATE TRIGGER attempt_account_epoch BEFORE INSERT ON attempts
FOR EACH ROW EXECUTE FUNCTION bind_attempt_account_epoch();
CREATE FUNCTION bind_publication_account_epoch() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    SELECT account_epoch INTO STRICT NEW.account_epoch FROM players WHERE id=NEW.owner_id;
    RETURN NEW;
END $$;
CREATE TRIGGER publication_account_epoch BEFORE INSERT ON publication_jobs
FOR EACH ROW EXECUTE FUNCTION bind_publication_account_epoch();
