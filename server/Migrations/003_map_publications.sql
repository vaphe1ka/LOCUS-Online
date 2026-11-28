-- Immutable package inventory, separate from current catalog pointers.
CREATE TABLE map_publications (
    id uuid PRIMARY KEY,
    set_id uuid NOT NULL REFERENCES song_sets(id),
    archive_sha256 text NOT NULL CHECK (archive_sha256 ~ '^[0-9a-f]{64}$'),
    archive_bytes bigint NOT NULL CHECK (archive_bytes BETWEEN 1 AND 335544320),
    title text NOT NULL,
    artist text NOT NULL,
    audio_sample_frames bigint NOT NULL CHECK (audio_sample_frames > 0),
    audio_sample_rate integer NOT NULL CHECK (audio_sample_rate > 0),
    audio_channels integer NOT NULL CHECK (audio_channels > 0),
    difficulty_version integer NOT NULL CHECK (difficulty_version > 0),
    published_at timestamptz NOT NULL DEFAULT now(),
    UNIQUE (set_id, archive_sha256, difficulty_version)
);
CREATE TABLE map_publication_files (
    publication_id uuid NOT NULL REFERENCES map_publications(id),
    name text NOT NULL CHECK (char_length(name) > 0),
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    bytes bigint NOT NULL CHECK (bytes BETWEEN 1 AND 335544320),
    PRIMARY KEY (publication_id, name)
);
-- Historical synthetic developer rows have no durable package inventory.
-- Only the trusted publication service creates real package-backed revisions.
ALTER TABLE revisions ADD COLUMN package_publication_id uuid REFERENCES map_publications(id);
CREATE UNIQUE INDEX revisions_package_difficulty ON revisions(package_publication_id, difficulty_id)
    WHERE package_publication_id IS NOT NULL;
