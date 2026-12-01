-- Preserve immutable history and current membership across withdrawal.
ALTER TABLE song_sets ADD COLUMN visibility text NOT NULL DEFAULT 'published'
    CHECK (visibility IN ('published','withdrawn','held'));
ALTER TABLE song_sets ADD COLUMN visibility_version bigint NOT NULL DEFAULT 0 CHECK (visibility_version>=0);
ALTER TABLE revisions ADD COLUMN withdrawn_by_set boolean NOT NULL DEFAULT false;
ALTER TABLE revisions ADD COLUMN current_before_withdrawal boolean NOT NULL DEFAULT false;
ALTER TABLE revisions ADD CONSTRAINT revisions_set_withdrawal CHECK (
    (NOT withdrawn_by_set AND NOT current_before_withdrawal) OR
    (withdrawn_by_set AND publication='withdrawn' AND NOT is_current AND NOT ranked));
ALTER TABLE attempts ADD COLUMN visibility_version bigint NOT NULL DEFAULT 0 CHECK (visibility_version>=0);
ALTER TABLE publication_jobs ADD COLUMN expected_visibility_version bigint CHECK (expected_visibility_version>=0);
UPDATE publication_jobs SET expected_visibility_version=0 WHERE expected_set_id IS NOT NULL;
CREATE TABLE set_visibility_audit (
    set_id uuid NOT NULL REFERENCES song_sets(id),
    version bigint NOT NULL CHECK (version>0),
    actor_id uuid NOT NULL REFERENCES players(id),
    publication_id uuid NOT NULL REFERENCES map_publications(id),
    previous_state text NOT NULL CHECK (previous_state IN ('published','withdrawn','held')),
    next_state text NOT NULL CHECK (next_state IN ('published','withdrawn','held')),
    reason text NOT NULL CHECK (char_length(reason) BETWEEN 1 AND 128),
    changed_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (set_id,version),
    CHECK (previous_state<>next_state)
);
