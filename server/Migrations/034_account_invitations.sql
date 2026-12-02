-- Closed beta admission. Invitation proves operator approval for an exact
-- signed issuer/subject, never possession of an email or a public handle.
CREATE TABLE account_invitations (
    issuer text COLLATE "C" NOT NULL CHECK(octet_length(issuer) BETWEEN 1 AND 512),
    subject text COLLATE "C" NOT NULL CHECK(octet_length(subject) BETWEEN 1 AND 255),
    display_name text NOT NULL CHECK(display_name COLLATE "C" ~ '^[A-Za-z0-9_]{3,24}$'),
    issued_at timestamptz NOT NULL DEFAULT now(),
    expires_at timestamptz NOT NULL,
    revoked_at timestamptz,
    consumed_at timestamptz,
    player_id uuid REFERENCES players(id),
    PRIMARY KEY (issuer,subject),
    CHECK(expires_at>issued_at),
    CHECK((consumed_at IS NULL)=(player_id IS NULL)),
    CHECK(revoked_at IS NULL OR consumed_at IS NULL),
    CHECK(consumed_at IS NULL OR consumed_at>=issued_at),
    UNIQUE(player_id)
);
