-- Authoritative metadata from the verified manifest. Old packages have
-- unknown mapper/tags until a new snapshot is published.
CREATE EXTENSION IF NOT EXISTS pg_trgm;
ALTER TABLE map_publications ADD COLUMN mapper text NOT NULL DEFAULT '',
    ADD COLUMN tags text[] NOT NULL DEFAULT '{}';
ALTER TABLE song_sets ADD COLUMN mapper text NOT NULL DEFAULT '',
    ADD COLUMN tags text[] NOT NULL DEFAULT '{}',
    ADD COLUMN search_text text NOT NULL DEFAULT '';
CREATE FUNCTION locus_catalog_search_text() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.search_text := lower(normalize(NEW.title || E'\n' || NEW.artist || E'\n' ||
        NEW.mapper || E'\n' || array_to_string(NEW.tags,E'\n'), NFC));
    RETURN NEW;
END $$;
CREATE TRIGGER song_sets_search_text BEFORE INSERT OR UPDATE OF title,artist,mapper,tags ON song_sets
    FOR EACH ROW EXECUTE FUNCTION locus_catalog_search_text();
UPDATE song_sets SET title=title;
CREATE INDEX song_sets_search_trgm ON song_sets USING gin(search_text gin_trgm_ops)
    WHERE visibility='published';
CREATE INDEX revisions_catalog_stars ON revisions(stars,id) WHERE is_current AND publication='published';
CREATE INDEX revisions_catalog_ranked ON revisions(ranked,id) WHERE is_current AND publication='published';
CREATE INDEX difficulties_set ON difficulties(set_id,id);
