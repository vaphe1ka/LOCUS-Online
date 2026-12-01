-- Package revision IDs remain immutable replay inputs. Each existing
-- revision starts its own competition; do not retrospectively merge scores
-- or resurrect rank approval based on an inferred publication history.
ALTER TABLE revisions ADD COLUMN competition_id uuid;
UPDATE revisions SET competition_id=id;
ALTER TABLE revisions ALTER COLUMN competition_id SET NOT NULL;
ALTER TABLE revisions ADD CONSTRAINT revisions_competition_identity
    UNIQUE (id,difficulty_id,gameplay_sha256,audio_sha256,difficulty_version,audio_duration_ms);
ALTER TABLE revisions ADD CONSTRAINT revisions_competition_content
    FOREIGN KEY (competition_id,difficulty_id,gameplay_sha256,audio_sha256,difficulty_version,audio_duration_ms)
    REFERENCES revisions(id,difficulty_id,gameplay_sha256,audio_sha256,difficulty_version,audio_duration_ms);
CREATE INDEX revisions_competition_members ON revisions(competition_id,id);

-- A score may come from an older package in the active competition, but
-- never from a removed difficulty or a superseded gameplay competition.
DROP MATERIALIZED VIEW global_ranking_v1;
CREATE MATERIALIZED VIEW global_ranking_v1 AS
WITH best AS (
    SELECT DISTINCT ON (a.player_id,r.difficulty_id)
        a.player_id,r.difficulty_id,v.pp,v.accuracy_percent,a.id AS attempt_id
    FROM verified_scores v
    JOIN attempts a ON a.id=v.attempt_id
    JOIN revisions r ON r.id=a.revision_id
    JOIN revisions active ON active.difficulty_id=r.difficulty_id AND active.is_current
        AND active.competition_id=r.competition_id AND active.publication='published' AND active.ranked
    JOIN players p ON p.id=a.player_id
    WHERE p.active AND r.publication='published' AND r.ranked
        AND v.rank_approved AND v.performance_version=2 AND v.difficulty_version=5 AND v.pp>0
    ORDER BY a.player_id,r.difficulty_id,v.pp DESC,v.accuracy_percent DESC,a.id
), ordered AS (
    SELECT player_id,pp,row_number() OVER (
        PARTITION BY player_id ORDER BY pp DESC,accuracy_percent DESC,attempt_id
    ) AS position
    FROM best
)
SELECT player_id,count(*) AS ranked_difficulties,
    round(sum(pp::numeric * power(0.95::numeric,(position-1)::numeric))
        FILTER (WHERE position<=100),6) AS total_pp
FROM ordered GROUP BY player_id;
CREATE UNIQUE INDEX global_ranking_v1_player ON global_ranking_v1(player_id);
CREATE INDEX global_ranking_v1_order ON global_ranking_v1(total_pp DESC,player_id);
UPDATE global_ranking_snapshot SET refreshed_at=now() WHERE singleton;
