ALTER TABLE attempts ADD COLUMN verification_runs integer NOT NULL DEFAULT 0
    CHECK (verification_runs BETWEEN 0 AND 3);
ALTER TABLE attempts ADD CONSTRAINT attempts_verification_claim
    CHECK (state <> 'running' OR verification_runs > 0);
CREATE UNIQUE INDEX attempts_one_running ON attempts ((1)) WHERE state='running';

-- Legacy fixture scores predate timing statistics. New verifier commits
-- populate all fields together with the attempt's verified state.
ALTER TABLE verified_scores ADD COLUMN stars double precision CHECK (stars >= 0 AND stars < 'Infinity'::float8);
ALTER TABLE verified_scores ADD COLUMN timed_hits integer CHECK (timed_hits = perfect+good+bad);
ALTER TABLE verified_scores ADD COLUMN mean_error_ms double precision CHECK (mean_error_ms > '-Infinity'::float8 AND mean_error_ms < 'Infinity'::float8);
ALTER TABLE verified_scores ADD COLUMN unstable_rate double precision CHECK (unstable_rate >= 0 AND unstable_rate < 'Infinity'::float8);
ALTER TABLE verified_scores ADD COLUMN histogram integer[] CHECK (cardinality(histogram)=36);
ALTER TABLE verified_scores ADD CONSTRAINT verified_scores_timing_complete CHECK (
    (stars IS NULL AND timed_hits IS NULL AND mean_error_ms IS NULL AND unstable_rate IS NULL AND histogram IS NULL)
    OR (stars IS NOT NULL AND timed_hits IS NOT NULL AND mean_error_ms IS NOT NULL AND unstable_rate IS NOT NULL AND histogram IS NOT NULL)
);
