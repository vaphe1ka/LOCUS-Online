-- Full snapshot removal revokes prior public revisions without deleting replay input.
CREATE TABLE difficulty_removal_audit (
    difficulty_id uuid NOT NULL REFERENCES difficulties(id),
    publication_id uuid NOT NULL REFERENCES map_publications(id),
    actor_id uuid NOT NULL REFERENCES players(id),
    reason text NOT NULL CHECK (reason='snapshot_removal'),
    removed_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (difficulty_id,publication_id)
);
-- Reconcile previously removed members of sets with an identifiable current
-- snapshot. No synthetic/legacy sets or still-current members are changed.
-- Historical audit actors cannot be reconstructed, so do not invent entries.
UPDATE revisions r SET publication='withdrawn',ranked=false,is_current=false,
    withdrawn_by_set=false,current_before_withdrawal=false
FROM difficulties d
WHERE r.difficulty_id=d.id AND r.package_publication_id IS NOT NULL
    AND (r.publication='published' OR r.withdrawn_by_set)
    AND NOT EXISTS (SELECT 1 FROM revisions member WHERE member.difficulty_id=d.id
        AND (member.is_current OR member.current_before_withdrawal))
    AND EXISTS (SELECT 1 FROM difficulties current_d JOIN revisions member ON member.difficulty_id=current_d.id
        WHERE current_d.set_id=d.set_id AND member.package_publication_id IS NOT NULL
          AND (member.is_current OR member.current_before_withdrawal));
REFRESH MATERIALIZED VIEW global_ranking_v1;
