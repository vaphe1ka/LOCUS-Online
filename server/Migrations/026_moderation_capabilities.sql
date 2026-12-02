CREATE TABLE player_capabilities (
    player_id uuid NOT NULL REFERENCES players(id),
    capability text NOT NULL CHECK(capability IN ('administrator','moderator','ranking-reviewer')),
    granted_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY(player_id,capability)
);
-- Append-only through the application; operator bootstrap has no fabricated
-- player actor. PostgreSQL identity provides a stable newest-first cursor.
CREATE TABLE moderation_audit (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    actor_id uuid REFERENCES players(id),
    actor_kind text NOT NULL CHECK(actor_kind IN ('player','operator')),
    target text NOT NULL CHECK(char_length(target) BETWEEN 1 AND 64),
    target_id uuid NOT NULL,
    action text NOT NULL CHECK(char_length(action) BETWEEN 1 AND 64),
    previous_state text NOT NULL CHECK(char_length(previous_state) BETWEEN 1 AND 128),
    next_state text NOT NULL CHECK(char_length(next_state) BETWEEN 1 AND 128),
    reason text NOT NULL CHECK(char_length(reason) BETWEEN 1 AND 256 AND octet_length(reason)<=1024),
    changed_at timestamptz NOT NULL DEFAULT now(),
    CHECK((actor_kind='player')=(actor_id IS NOT NULL))
);
CREATE INDEX moderation_audit_target ON moderation_audit(target,target_id,id DESC);
