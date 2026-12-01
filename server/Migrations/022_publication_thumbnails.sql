-- Derived, fixed 192x108 RGB24 raster, separate from immutable archive files.
-- Existing publications keep NULL until a new package snapshot is published.
ALTER TABLE map_publications ADD COLUMN thumbnail_sha256 text
    CHECK (thumbnail_sha256 ~ '^[0-9a-f]{64}$');
