-- Preserve all historical scores; use only the current physical rating and PP versions.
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
        AND v.rank_approved AND v.performance_version=4 AND v.difficulty_version=7 AND v.pp>0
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
