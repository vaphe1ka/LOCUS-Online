-- Rebuildable Ranking V1 projection; one slot per stable difficulty.
CREATE MATERIALIZED VIEW global_ranking_v1 AS
WITH best AS (
    SELECT DISTINCT ON (a.player_id,r.difficulty_id)
        a.player_id,r.difficulty_id,v.pp,v.accuracy_percent,a.id AS attempt_id
    FROM verified_scores v
    JOIN attempts a ON a.id=v.attempt_id
    JOIN revisions r ON r.id=a.revision_id
    JOIN players p ON p.id=a.player_id
    WHERE p.active AND r.publication='published' AND r.ranked
        AND v.rank_approved AND v.performance_version=1 AND v.pp>0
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
CREATE TABLE global_ranking_snapshot (
    singleton boolean PRIMARY KEY CHECK (singleton),
    refreshed_at timestamptz NOT NULL
);
INSERT INTO global_ranking_snapshot(singleton,refreshed_at) VALUES (true,now());
