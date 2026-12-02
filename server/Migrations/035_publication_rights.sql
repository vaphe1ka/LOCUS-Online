-- Record only an actual declaration from the upload request. Legacy and
-- trusted operator imports remain version 0, not retroactively certified.
ALTER TABLE publication_jobs ADD COLUMN rights_version integer NOT NULL DEFAULT 0
    CHECK (rights_version IN (0,1));
ALTER TABLE publication_jobs ADD CONSTRAINT publication_rights_http
    CHECK (rights_version=0 OR (http_ingress AND has_precondition));
-- created_at, owner, digest, length and the declaration version together
-- form the receipt. Prevent a retry or later update from rewriting consent.
CREATE FUNCTION preserve_publication_rights() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.rights_version<>NEW.rights_version THEN
        RAISE EXCEPTION 'Immutable publication declaration';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER publication_rights_immutable BEFORE UPDATE OF rights_version ON publication_jobs
FOR EACH ROW EXECUTE FUNCTION preserve_publication_rights();
