"""Real PostgreSQL: fresh/concurrent install, v1 upgrade and tamper rejection."""
import hashlib
import os
from pathlib import Path
import subprocess
import sys

dll = Path(sys.argv[1]).resolve()
repo = Path(__file__).resolve().parents[2]
base_env = os.environ.copy()

def psql(sql, database="locus", expected=True):
    result = subprocess.run(
        ["psql", "-X", "-qAt", "-v", "ON_ERROR_STOP=1",
         "-h", "127.0.0.1", "-U", "locus", "-d", database, "-c", sql],
        capture_output=True, text=True, timeout=30)
    assert (result.returncode == 0) == expected, (sql, result.stderr)
    return result.stdout.strip()

def migrate(database="locus", expected=True):
    env = dict(base_env)
    env["ConnectionStrings__Locus"] = env["ConnectionStrings__Locus"].replace(
        "Database=locus;", f"Database={database};")
    result = subprocess.run(["dotnet", str(dll), "migrate"], env=env,
                            capture_output=True, text=True, timeout=130)
    assert (result.returncode == 0) == expected, result.stderr
    return result

def checksum(name):
    sql = (repo / "server" / "Migrations" / name).read_text(encoding="utf-8")
    return hashlib.sha256(sql.encode("utf-8")).hexdigest().upper()

# Two real migrators against a fresh database must both succeed.
first = subprocess.Popen(["dotnet", str(dll), "migrate"], env=base_env)
try:
    migrate()
finally:
    assert first.wait(timeout=130) == 0
migrate()
assert psql("SELECT string_agg(version::text, ',' ORDER BY version) FROM schema_migrations") == "1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,33,34,35,36,37"

# Reconstruct exactly the previously shipped schema, including its checksum.
psql("CREATE DATABASE locus_upgrade")
v1 = (repo / "server" / "Migrations" / "001_initial.sql").read_text(encoding="utf-8")
psql("""
CREATE TABLE schema_migrations (
  version integer PRIMARY KEY, checksum text NOT NULL,
  applied_at timestamptz NOT NULL DEFAULT now()
);
""" + v1 + f"""
INSERT INTO schema_migrations(version, checksum) VALUES (1, '{checksum("001_initial.sql")}');
INSERT INTO players(id,display_name,normalized_name)
VALUES ('aaaaaaaa-0000-0000-0000-000000000001','Existing','existing');
""", "locus_upgrade")
migrate("locus_upgrade")
migrate("locus_upgrade")
assert psql("SELECT display_name FROM players", "locus_upgrade") == "Existing"
assert psql("SELECT count(*) FROM schema_migrations", "locus_upgrade") == "37"

# Reject altered checksums, missing prefixes, unknown versions.
for damage, restore in [
    ("UPDATE schema_migrations SET checksum='tampered' WHERE version=1",
     f"UPDATE schema_migrations SET checksum='{checksum('001_initial.sql')}' WHERE version=1"),
    ("DELETE FROM schema_migrations WHERE version=1",
     f"INSERT INTO schema_migrations(version,checksum) VALUES (1,'{checksum('001_initial.sql')}')"),
    ("INSERT INTO schema_migrations(version,checksum) VALUES (2147483647,'unknown')",
     "DELETE FROM schema_migrations WHERE version=2147483647"),
]:
    psql(damage, "locus_upgrade")
    migrate("locus_upgrade", expected=False)
    psql(restore, "locus_upgrade")
    migrate("locus_upgrade")

# Identity mapping must not collapse distinct case-sensitive subjects or issuers.
db = "locus_upgrade"
p1 = "aaaaaaaa-0000-0000-0000-000000000001"
p2 = "aaaaaaaa-0000-0000-0000-000000000002"
psql(f"INSERT INTO players(id,display_name,normalized_name) VALUES ('{p2}','Other','other')", db)
def bind(issuer, subject, player, expected=True):
    psql(f"INSERT INTO player_identities(issuer,subject,player_id) VALUES ('{issuer}','{subject}','{player}')", db, expected)
bind("https://issuer.example", "Subject", p1)
bind("https://issuer.example", "subject", p2)
bind("https://issuer.example", "Subject", p2, False)
bind("https://issuer.example", "OtherSubject", p1, False)
bind("https://second.example", "Subject", p2)
bind("https://third.example", "Subject", "aaaaaaaa-0000-0000-0000-000000000003", False)
bind("https://third.example", "", p1, False)
assert psql("SELECT count(*) FROM player_identities", db) == "3"
print("Migration and identity constraints passed.")

# Exercise the real materialized formula on an isolated upgraded database.
# The fixture includes repeats, an inactive player, unapproved and old PP V3 scores.
seed=(repo / "server" / "tests" / "seed.sql").read_text(encoding="utf-8")
assert psql("BEGIN;\n"+seed+"""
UPDATE competition_reviews SET status='ranked',version=version+1 WHERE competition_id='30000000-0000-0000-0000-000000000002';
INSERT INTO revisions(id,difficulty_id,title,gameplay_sha256,manifest_sha256,chart_sha256,audio_sha256,
    package_key,audio_duration_ms,difficulty_version,stars,key_presses,publication,ranked,is_current,published_at,competition_id)
SELECT ('30000000-0000-0000-0000-00000000000'||n)::uuid,
    ('20000000-0000-0000-0000-00000000000'||CASE WHEN n=6 THEN 1 ELSE n-3 END)::uuid,
    'Historical',repeat(CASE WHEN n=6 THEN 'f' ELSE 'a' END,64),repeat('b',64),repeat('c',64),repeat('d',64),
    'fixture',3000,7,2.0,3,'published',true,false,now(),
    ('30000000-0000-0000-0000-00000000000'||CASE WHEN n=6 THEN n ELSE n-3 END)::uuid
FROM generate_series(4,6) n;
INSERT INTO attempts(id,player_id,revision_id,idempotency_key,rate_percent,mod_flags,mod_seed,judgement_version,replay_key,replay_sha256,state)
SELECT ('40000000-0000-0000-0000-00000000000'||n)::uuid,
    '00000000-0000-0000-0000-000000000001',
    ('30000000-0000-0000-0000-00000000000'||(n-3))::uuid,
    ('50000000-0000-0000-0000-00000000000'||n)::uuid,100,0,0,1,'fixture',repeat('e',64),'legacy'
FROM generate_series(7,9) n;
INSERT INTO verified_scores(attempt_id,perfect,good,bad,miss,max_combo,accuracy_percent,difficulty_version,performance_version,pp,rank_approved,board_approved)
SELECT ('40000000-0000-0000-0000-00000000000'||n)::uuid,3,0,0,0,3,100,7,4,
    CASE WHEN n=7 THEN 30 WHEN n=9 THEN 999 ELSE 10 END,true,true FROM generate_series(7,9) n;
DELETE FROM global_ranking_v1;
INSERT INTO global_ranking_v1(player_id,ranked_difficulties,total_pp)
SELECT player_id,ranked_difficulties,total_pp FROM global_ranking_computed_v1;
-- Recompute one owner's contribution and prove that the incremental
-- projection is identical to the full canonical calculation.
UPDATE verified_scores SET rank_approved=false WHERE attempt_id='40000000-0000-0000-0000-000000000007';
DELETE FROM global_ranking_v1 WHERE player_id='00000000-0000-0000-0000-000000000001';
INSERT INTO global_ranking_v1(player_id,ranked_difficulties,total_pp)
SELECT player_id,ranked_difficulties,total_pp FROM global_ranking_computed_v1
WHERE player_id='00000000-0000-0000-0000-000000000001';
DO $check$ BEGIN
IF EXISTS((SELECT * FROM global_ranking_v1 EXCEPT SELECT * FROM global_ranking_computed_v1)
    UNION ALL (SELECT * FROM global_ranking_computed_v1 EXCEPT SELECT * FROM global_ranking_v1))
THEN RAISE EXCEPTION 'Incremental ranking differs from full rebuild'; END IF;
END $check$;
UPDATE verified_scores SET rank_approved=true WHERE attempt_id='40000000-0000-0000-0000-000000000007';
DELETE FROM global_ranking_v1 WHERE player_id='00000000-0000-0000-0000-000000000001';
INSERT INTO global_ranking_v1(player_id,ranked_difficulties,total_pp)
SELECT player_id,ranked_difficulties,total_pp FROM global_ranking_computed_v1
WHERE player_id='00000000-0000-0000-0000-000000000001';
SELECT string_agg(p.display_name||':'||g.total_pp::text||':'||g.ranked_difficulties::text,',' ORDER BY g.total_pp DESC)
FROM global_ranking_v1 g JOIN players p ON p.id=g.player_id;
ROLLBACK;
""",db) == "Alpha:39.500000:2,Beta:15.000000:1"
print("Global ranking weights, shared competition and obsolete score exclusion passed.")
