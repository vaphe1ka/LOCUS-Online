-- Publication identity is not content identity. Explicit updates can
-- restore old archive bytes without reactivating historical revisions.
ALTER TABLE map_publications DROP CONSTRAINT map_publications_set_id_archive_sha256_difficulty_version_key;
CREATE INDEX map_publications_archive_history
    ON map_publications(set_id,archive_sha256,difficulty_version,published_at,id);
