-- Preserve the owner-controlled visibility underneath an independent hold.
-- Unknown legacy holds remain fail-closed and require operator investigation.
ALTER TABLE song_sets ADD COLUMN held_from text;
ALTER TABLE song_sets ADD CONSTRAINT song_sets_held_from CHECK (
    held_from IS NULL OR (visibility='held' AND held_from IN ('published','withdrawn')));
CREATE INDEX song_sets_moderation_holds ON song_sets(id) WHERE visibility='held';
