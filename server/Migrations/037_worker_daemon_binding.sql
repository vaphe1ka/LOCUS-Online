-- Prevent automatic reconciliation against a different daemon profile.
-- Historical worker invocations used the rootful local daemon exclusively.
CREATE TABLE worker_daemon_binding (
    singleton boolean PRIMARY KEY CHECK(singleton),
    mode text CHECK(mode IN ('rootful','rootless'))
);
INSERT INTO worker_daemon_binding(singleton,mode)
SELECT true,CASE WHEN EXISTS(SELECT 1 FROM publication_jobs WHERE runs>0 OR state='running')
    OR EXISTS(SELECT 1 FROM attempts WHERE verification_runs>0 OR state='running')
    THEN 'rootful' ELSE NULL END;
