-- Private operator workflow, not a public moderation queue or automatic erasure.
CREATE TABLE privacy_requests (
    id uuid PRIMARY KEY,
    player_id uuid NOT NULL REFERENCES players(id),
    kind text NOT NULL CHECK(kind IN ('export','deletion')),
    version integer NOT NULL CHECK(version BETWEEN 1 AND 2147483646),
    sequence bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    state text NOT NULL DEFAULT 'pending' CHECK(state IN ('pending','fulfilled','declined')),
    resolved_at timestamptz,
    CHECK((state='pending')=(resolved_at IS NULL)),
    CHECK(resolved_at IS NULL OR resolved_at>=created_at),
    UNIQUE(player_id,kind,version)
);
CREATE UNIQUE INDEX privacy_requests_one_pending ON privacy_requests(player_id,kind) WHERE state='pending';
CREATE INDEX privacy_requests_pending_sequence ON privacy_requests(sequence) WHERE state='pending';
