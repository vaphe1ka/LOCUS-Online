-- Preserve prior public approvals; never expose previously private scores by inference.
ALTER TABLE verified_scores ADD COLUMN board_approved boolean NOT NULL DEFAULT false;
UPDATE verified_scores SET board_approved=true WHERE rank_approved;
ALTER TABLE verified_scores ADD CONSTRAINT verified_scores_rank_requires_board
    CHECK (NOT rank_approved OR board_approved);
CREATE INDEX verified_scores_board_order ON verified_scores(performance_version,difficulty_version,pp DESC,accuracy_percent DESC,attempt_id)
    WHERE board_approved;
