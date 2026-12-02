-- Original verified output remains immutable except for live approval fields.
CREATE TABLE score_recalculation_generations (
    id uuid PRIMARY KEY,
    judgement_version integer NOT NULL CHECK(judgement_version>0),
    difficulty_version integer NOT NULL CHECK(difficulty_version>0),
    performance_version integer NOT NULL CHECK(performance_version>0),
    created_at timestamptz NOT NULL DEFAULT now(),
    sealed_at timestamptz
);
CREATE UNIQUE INDEX score_recalculation_one_build ON score_recalculation_generations ((1)) WHERE sealed_at IS NULL;
CREATE TABLE score_recalculation_values (
    generation_id uuid NOT NULL REFERENCES score_recalculation_generations(id) ON DELETE CASCADE,
    attempt_id uuid NOT NULL REFERENCES verified_scores(attempt_id),
    pp double precision NOT NULL CHECK(pp>=0 AND pp<'Infinity'::float8),
    stars double precision NOT NULL CHECK(stars>=0 AND stars<'Infinity'::float8),
    computed_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY(generation_id,attempt_id)
);
CREATE TABLE score_recalculation_active (
    singleton boolean PRIMARY KEY CHECK(singleton),
    generation_id uuid REFERENCES score_recalculation_generations(id)
);
INSERT INTO score_recalculation_active(singleton,generation_id) VALUES(true,NULL);
-- Same-formula generation overlays PP/stars only; historical records and
-- scores verified after sealing retain the original value. Approval is live.
CREATE VIEW effective_verified_scores AS
SELECT v.attempt_id,v.perfect,v.good,v.bad,v.miss,v.max_combo,v.accuracy_percent,
    v.difficulty_version,v.performance_version,COALESCE(c.pp,v.pp) AS pp,
    v.rank_approved,v.verified_at,COALESCE(c.stars,v.stars) AS stars,
    v.timed_hits,v.mean_error_ms,v.unstable_rate,v.histogram,v.board_approved
FROM verified_scores v
CROSS JOIN score_recalculation_active active
LEFT JOIN score_recalculation_generations g ON g.id=active.generation_id
    AND g.difficulty_version=v.difficulty_version AND g.performance_version=v.performance_version
LEFT JOIN score_recalculation_values c ON c.generation_id=g.id AND c.attempt_id=v.attempt_id
WHERE active.singleton;

CREATE OR REPLACE VIEW ranked_best_v1 AS
SELECT DISTINCT ON (a.player_id,r.difficulty_id)
    a.player_id,r.difficulty_id,a.id AS attempt_id,a.revision_id,
    v.pp,v.accuracy_percent,v.max_combo,a.rate_percent,a.mod_flags
FROM attempts a
JOIN effective_verified_scores v ON v.attempt_id=a.id
JOIN revisions r ON r.id=a.revision_id
JOIN revisions active ON active.difficulty_id=r.difficulty_id AND active.is_current
    AND active.competition_id=r.competition_id AND active.publication='published' AND active.ranked
JOIN difficulties d ON d.id=active.difficulty_id
JOIN song_sets s ON s.id=d.set_id AND s.visibility='published'
JOIN players p ON p.id=a.player_id AND p.active
WHERE r.publication='published' AND r.ranked AND v.rank_approved
    AND v.performance_version=4 AND v.difficulty_version=7 AND v.pp>0
ORDER BY a.player_id,r.difficulty_id,v.pp DESC,v.accuracy_percent DESC,a.id;

