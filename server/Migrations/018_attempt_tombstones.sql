-- Preemptive abandonment is deliberately not a revision lookup.
-- A client may freeze an opaque request before its original PUT reaches
-- the API, without learning whether any hidden revision exists.
CREATE TABLE attempt_tombstones (
    player_id uuid NOT NULL REFERENCES players(id),
    request_id uuid NOT NULL,
    revision_id uuid NOT NULL,
    rate_percent integer NOT NULL CHECK (rate_percent BETWEEN 50 AND 150),
    mod_flags integer NOT NULL CHECK (mod_flags BETWEEN 0 AND 511),
    created_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (player_id,request_id)
);
CREATE INDEX attempt_tombstones_recent ON attempt_tombstones(created_at,player_id);
