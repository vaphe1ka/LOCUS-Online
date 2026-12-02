-- One mutable review record for each immutable competition identity.
CREATE TABLE competition_reviews (
    competition_id uuid PRIMARY KEY REFERENCES revisions(id) ON DELETE CASCADE,
    status text NOT NULL CHECK(status IN ('unranked','pending','qualified','ranked','loved')),
    version bigint NOT NULL DEFAULT 0 CHECK(version>=0),
    changed_at timestamptz NOT NULL DEFAULT now()
);
INSERT INTO competition_reviews(competition_id,status)
SELECT competition_id,CASE WHEN bool_or(ranked) THEN 'ranked' ELSE 'unranked' END
FROM revisions GROUP BY competition_id;
CREATE INDEX competition_reviews_queue ON competition_reviews(competition_id) WHERE status IN ('pending','qualified');

-- A new immutable root gets its review record atomically with publication.
CREATE FUNCTION initialize_competition_review() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.id=NEW.competition_id THEN
        INSERT INTO competition_reviews(competition_id,status)
        VALUES(NEW.id,CASE WHEN NEW.ranked THEN 'ranked' ELSE 'unranked' END);
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER revision_competition_review AFTER INSERT ON revisions
FOR EACH ROW EXECUTE FUNCTION initialize_competition_review();

-- Ranked is a denormalized hot-read projection, updated synchronously.
CREATE FUNCTION project_competition_rank() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    UPDATE revisions SET ranked=(NEW.status='ranked' AND publication='published')
    WHERE competition_id=NEW.competition_id
      AND ranked IS DISTINCT FROM (NEW.status='ranked' AND publication='published');
    RETURN NEW;
END $$;
CREATE TRIGGER competition_rank_projection AFTER UPDATE OF status ON competition_reviews
FOR EACH ROW WHEN(OLD.status IS DISTINCT FROM NEW.status) EXECUTE FUNCTION project_competition_rank();
