CREATE TABLE player_reports (
    id uuid PRIMARY KEY,
    reporter_id uuid NOT NULL REFERENCES players(id),
    request_id uuid NOT NULL,
    target text NOT NULL CHECK(target IN ('revision','player','score')),
    target_id uuid NOT NULL,
    reason text NOT NULL CHECK(char_length(reason) BETWEEN 1 AND 256),
    evidence jsonb NOT NULL CHECK(jsonb_typeof(evidence)='object' AND octet_length(evidence::text)<=4096),
    state text NOT NULL DEFAULT 'open' CHECK(state IN ('open','resolved','dismissed','appealed')),
    version bigint NOT NULL DEFAULT 0 CHECK(version>=0),
    appealed boolean NOT NULL DEFAULT false,
    created_at timestamptz NOT NULL DEFAULT now(),
    changed_at timestamptz NOT NULL DEFAULT now(),
    UNIQUE(reporter_id,request_id)
);
CREATE UNIQUE INDEX player_reports_open_target ON player_reports(reporter_id,target,target_id)
    WHERE state IN ('open','appealed');
CREATE INDEX player_reports_admission ON player_reports(reporter_id,created_at DESC);
CREATE INDEX player_reports_queue ON player_reports(id) WHERE state IN ('open','appealed');
CREATE INDEX attempts_replay_evidence ON attempts(replay_sha256,player_id) WHERE state='verified';
CREATE INDEX verified_scores_review_queue ON verified_scores(attempt_id) WHERE NOT board_approved;
