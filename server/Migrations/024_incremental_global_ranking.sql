-- Ranking V1 retains its existing weighting and stable-difficulty identity.
-- Canonical best scores serve the profile, incremental projection and rebuild.
CREATE VIEW ranked_best_v1 AS
SELECT DISTINCT ON (a.player_id,r.difficulty_id)
    a.player_id,r.difficulty_id,a.id AS attempt_id,a.revision_id,
    v.pp,v.accuracy_percent,v.max_combo,a.rate_percent,a.mod_flags
FROM attempts a
JOIN verified_scores v ON v.attempt_id=a.id
JOIN revisions r ON r.id=a.revision_id
JOIN revisions active ON active.difficulty_id=r.difficulty_id AND active.is_current
    AND active.competition_id=r.competition_id AND active.publication='published' AND active.ranked
JOIN difficulties d ON d.id=active.difficulty_id
JOIN song_sets s ON s.id=d.set_id AND s.visibility='published'
JOIN players p ON p.id=a.player_id AND p.active
WHERE r.publication='published' AND r.ranked AND v.rank_approved
    AND v.performance_version=4 AND v.difficulty_version=7 AND v.pp>0
ORDER BY a.player_id,r.difficulty_id,v.pp DESC,v.accuracy_percent DESC,a.id;

CREATE VIEW global_ranking_computed_v1 AS
WITH ordered AS (
    SELECT player_id,pp,row_number() OVER (
        PARTITION BY player_id ORDER BY pp DESC,accuracy_percent DESC,attempt_id
    ) AS position
    FROM ranked_best_v1
)
SELECT player_id,count(*) AS ranked_difficulties,
    round(sum(pp::numeric * power(0.95::numeric,(position-1)::numeric))
        FILTER (WHERE position<=100),6) AS total_pp
FROM ordered GROUP BY player_id;

DROP MATERIALIZED VIEW global_ranking_v1;
CREATE TABLE global_ranking_v1 (
    player_id uuid PRIMARY KEY REFERENCES players(id),
    ranked_difficulties bigint NOT NULL CHECK(ranked_difficulties>0),
    total_pp numeric NOT NULL CHECK(total_pp>=0)
);
CREATE INDEX global_ranking_v1_order ON global_ranking_v1(total_pp DESC,player_id);
CREATE INDEX attempts_player_revision ON attempts(player_id,revision_id,id);
INSERT INTO global_ranking_v1(player_id,ranked_difficulties,total_pp)
SELECT player_id,ranked_difficulties,total_pp FROM global_ranking_computed_v1;
UPDATE global_ranking_snapshot SET refreshed_at=now() WHERE singleton;
