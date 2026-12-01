-- Freeze the intended target with the request before reading the body.
-- Legacy HTTP jobs retain their history but cannot make new blind updates.
ALTER TABLE publication_jobs ADD COLUMN has_precondition boolean NOT NULL DEFAULT false;
ALTER TABLE publication_jobs ADD COLUMN expected_set_id uuid;
ALTER TABLE publication_jobs ADD COLUMN expected_base_publication_id uuid;
ALTER TABLE publication_jobs ADD COLUMN failure_code text;
ALTER TABLE publication_jobs ADD CONSTRAINT publication_jobs_target_check
    CHECK ((expected_set_id IS NULL) = (expected_base_publication_id IS NULL)
        AND (expected_set_id IS NULL OR has_precondition)
        AND (NOT has_precondition OR http_ingress));
ALTER TABLE publication_jobs ADD CONSTRAINT publication_jobs_failure_code_check
    CHECK (failure_code IS NULL OR (state='rejected' AND failure_code='base_conflict'));
