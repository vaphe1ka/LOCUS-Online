"""Verify actual PostgreSQL runtime grants and startup rejection."""
import os
from pathlib import Path
import subprocess
import sys
import time
import urllib.request

dll=Path(sys.argv[1]).resolve()
repo=Path(__file__).resolve().parents[2]
role="locus_runtime_ci"
password="ci-runtime-only-password"
admin=os.environ.copy()
runtime=dict(admin,PGPASSWORD=password)
runtime["ConnectionStrings__Locus"]=(
    "Host=127.0.0.1;Port=5432;Database=locus;Username="+role+";Password="+password)
runtime["Deployment__RestrictedDatabase"]="true"

def sql(statement, *, user="locus", expected=True):
    env=admin if user=="locus" else runtime
    proc=subprocess.run(["psql","-X","-qAt","-v","ON_ERROR_STOP=1","-h","127.0.0.1",
                         "-U",user,"-d","locus","-c",statement],env=env,
                        text=True,capture_output=True,timeout=30)
    assert (proc.returncode==0)==expected,(statement,proc.stderr)
    return proc.stdout.strip()

sql(f"CREATE ROLE {role} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS")
for _ in range(2):
    subprocess.run(["psql","-X","-q","-v","ON_ERROR_STOP=1","-h","127.0.0.1",
                    "-U","locus","-d","locus","-v","runtime_role="+role,
                    "-f",str(repo/"infra/release/runtime-role.sql")],env=admin,check=True,timeout=30)
assert sql("SELECT count(*) FROM schema_migrations",user=role)=="37"
for statement in ("DELETE FROM schema_migrations", "UPDATE schema_migrations SET checksum='forged'",
                  "TRUNCATE players","ALTER TABLE players ADD COLUMN forged int",
                  "CREATE TABLE public.forged(id int)","CREATE TEMP TABLE forged(id int)",
                  "CREATE SCHEMA forged","SET ROLE locus","CREATE ROLE forged"):
    sql(statement,user=role,expected=False)
sql("BEGIN; INSERT INTO players(id,display_name,normalized_name) VALUES "
    "('a0000000-0000-0000-0000-000000000001','RuntimeFixture','runtimefixture'); "
    "UPDATE players SET active=false WHERE normalized_name='runtimefixture'; "
    "DELETE FROM players WHERE normalized_name='runtimefixture'; ROLLBACK",user=role)
assert sql("SELECT count(*) FROM players WHERE normalized_name='runtimefixture'")=="0"

def start(env, expected):
    proc=subprocess.Popen(["dotnet",str(dll),"--urls","http://127.0.0.1:5089"],
                          env=env,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    try:
        if expected:
            for _ in range(80):
                assert proc.poll() is None,"restricted runtime rejected"
                try:
                    with urllib.request.urlopen("http://127.0.0.1:5089/health/ready",timeout=1) as response:
                        assert response.status==200
                    break
                except OSError:
                    time.sleep(.2)
            else:
                raise AssertionError("restricted runtime never became ready")
        else:
            assert proc.wait(timeout=40)!=0,"privileged runtime was accepted"
    finally:
        if proc.poll() is None:
            proc.terminate();proc.wait(timeout=15)

start(dict(admin,Deployment__RestrictedDatabase="true"),False)
start(runtime,True)
sql(f"GRANT UPDATE ON schema_migrations TO {role}")
try:
    start(runtime,False)
finally:
    sql(f"REVOKE UPDATE ON schema_migrations FROM {role}")
# A table-level privilege test alone misses a column-only ACL.
sql(f"GRANT UPDATE(checksum) ON schema_migrations TO {role}")
try:
    start(runtime,False)
finally:
    sql(f"REVOKE UPDATE(checksum) ON schema_migrations FROM {role}")
sql(f"GRANT SELECT(display_name) ON players TO {role} WITH GRANT OPTION")
try:
    start(runtime,False)
finally:
    sql(f"REVOKE GRANT OPTION FOR SELECT(display_name) ON players FROM {role}")
sql(f"GRANT pg_read_all_data TO {role}")
try:
    start(runtime,False)
finally:
    sql(f"REVOKE pg_read_all_data FROM {role}")
start(runtime,True)
# Dedicated profiles must reject role swaps and effective column grants.
api_role="locus_api_ci"
scheduler_role="locus_scheduler_ci"
def profile_env(name, profile):
    sql(f"CREATE ROLE {name} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS")
    for _ in range(2):
        subprocess.run(["psql","-X","-q","-v","ON_ERROR_STOP=1","-h","127.0.0.1",
                        "-U","locus","-d","locus","-v","runtime_role="+name,
                        "-v","runtime_profile="+profile,
                        "-f",str(repo/"infra/release/runtime-role.sql")],env=admin,check=True,timeout=30)
    return dict(runtime,ConnectionStrings__Locus=runtime["ConnectionStrings__Locus"].replace(
        "Username="+role+";","Username="+name+";"),Deployment__SeparatedDatabaseRoles="true")

api_env=profile_env(api_role,"api")
scheduler_env=profile_env(scheduler_role,"scheduler")
start(api_env,True)
start(scheduler_env,False)
start(dict(runtime,Deployment__SeparatedDatabaseRoles="true"),False)
for statement in ("SELECT mode FROM worker_daemon_binding",
                  "UPDATE worker_daemon_binding SET mode=NULL",
                  "DELETE FROM worker_daemon_binding"):
    sql(statement,user=api_role,expected=False)
for table in ("player_identities","account_invitations","privacy_requests",
              "player_capabilities","moderation_audit","player_reports"):
    sql("SELECT * FROM "+table,user=scheduler_role,expected=False)
    sql("DELETE FROM "+table,user=scheduler_role,expected=False)
# Both service roles can append their permitted audit events, but not
# overwrite history or mutate operator-only score recalculation state.
for user in (api_role,scheduler_role):
    for statement in ("DELETE FROM verified_scores",
                      "UPDATE verified_scores SET pp=9999 WHERE false",
                      "UPDATE score_recalculation_active SET generation_id=NULL",
                      "DELETE FROM score_recalculation_generations",
                      "UPDATE score_recalculation_values SET pp=0",
                      "DELETE FROM set_visibility_audit",
                      "DELETE FROM difficulty_removal_audit",
                      "UPDATE moderation_audit SET reason='forged'"):
        sql(statement,user=user,expected=False)
# Published bytes and competition identity are immutable to HTTP.
for user in (api_role,scheduler_role):
    for statement in ("DELETE FROM map_publication_files",
                      "DELETE FROM revisions",
                      "UPDATE map_publication_files SET sha256=repeat('a',64)",
                      "UPDATE map_publications SET archive_sha256=repeat('a',64)",
                      "UPDATE revisions SET gameplay_sha256=repeat('a',64)",
                      "UPDATE song_sets SET owner_id=gen_random_uuid()"):
        sql(statement,user=user,expected=False)
sql("UPDATE song_sets SET title='forged' WHERE false",user=api_role,expected=False)
sql("UPDATE song_sets SET visibility='withdrawn' WHERE false",user=scheduler_role,expected=False)
sql("UPDATE revisions SET publication='withdrawn',ranked=false,is_current=false WHERE false",user=api_role)
sql("UPDATE map_publications SET thumbnail_sha256=NULL WHERE false",user=scheduler_role)
sql(f"GRANT UPDATE(gameplay_sha256) ON revisions TO {api_role}")
try:
    start(api_env,False)
finally:
    sql(f"REVOKE UPDATE(gameplay_sha256) ON revisions FROM {api_role}")
for statement in ("DELETE FROM players",
                  "UPDATE players SET account_epoch=0",
                  "UPDATE players SET display_name='forged'",
                  "UPDATE player_identities SET subject='forged'",
                  "DELETE FROM player_identities",
                  "UPDATE player_capabilities SET granted_at=now()",
                  "UPDATE player_reports SET evidence='forged'",
                  "DELETE FROM player_reports",
                  "DELETE FROM attempt_tombstones",
                  "UPDATE attempt_tombstones SET rate_percent=100"):
    sql(statement,user=api_role,expected=False)
sql("UPDATE players SET active=false,suspension_reason='fixture' WHERE false",user=api_role)
sql("UPDATE player_reports SET version=version+1 WHERE false",user=api_role)
sql(f"GRANT UPDATE(subject) ON player_identities TO {api_role}")
try:
    start(api_env,False)
finally:
    sql(f"REVOKE UPDATE(subject) ON player_identities FROM {api_role}")
sql(f"GRANT INSERT(created_at) ON players TO {api_role}")
try:
    start(api_env,False)
finally:
    sql(f"REVOKE INSERT(created_at) ON players FROM {api_role}")
sql("UPDATE verified_scores SET board_approved=false,rank_approved=false WHERE false",user=api_role)
sql("UPDATE verified_scores SET board_approved=false WHERE false",user=scheduler_role,expected=False)
assert sql("SELECT has_table_privilege('verified_scores','INSERT')",user=api_role)=="f"
assert sql("SELECT has_table_privilege('verified_scores','INSERT')",user=scheduler_role)=="t"
assert sql("SELECT has_table_privilege('moderation_audit','INSERT')",user=scheduler_role)=="t"
sql(f"GRANT UPDATE(pp) ON verified_scores TO {api_role}")
try:
    start(api_env,False)
finally:
    sql(f"REVOKE UPDATE(pp) ON verified_scores FROM {api_role}")
sql(f"GRANT UPDATE(generation_id) ON score_recalculation_active TO {api_role}")
try:
    start(api_env,False)
finally:
    sql(f"REVOKE UPDATE(generation_id) ON score_recalculation_active FROM {api_role}")
sql("BEGIN; UPDATE worker_daemon_binding SET mode='rootful'; ROLLBACK",user=scheduler_role)
sql("UPDATE worker_daemon_binding SET singleton=true",user=scheduler_role,expected=False)
sql("DELETE FROM worker_daemon_binding",user=scheduler_role,expected=False)
sql(f"GRANT SELECT(mode) ON worker_daemon_binding TO {api_role}")
try:
    start(api_env,False)
finally:
    sql(f"REVOKE SELECT(mode) ON worker_daemon_binding FROM {api_role}")
start(api_env,True)
# HTTP may append audit records and redeem invitations, but only a
# trusted operator can issue/revoke invites or alter existing audit rows.
for statement in ("UPDATE moderation_audit SET reason='forged'",
                  "DELETE FROM moderation_audit",
                  "UPDATE privacy_requests SET state='fulfilled',resolved_at=now()",
                  "DELETE FROM privacy_requests",
                  "INSERT INTO privacy_requests(id,player_id,kind,version,state,resolved_at) "
                  "VALUES (gen_random_uuid(),gen_random_uuid(),'export',1,'fulfilled',now())",
                  "UPDATE account_invitations SET revoked_at=now()",
                  "UPDATE account_invitations SET expires_at=now()",
                  "DELETE FROM account_invitations",
                  "INSERT INTO account_invitations(issuer,subject,display_name,expires_at) "
                  "VALUES ('https://example.test','forged','Forged',now()+interval '1 day')"):
    sql(statement,user=api_role,expected=False)
sql("UPDATE account_invitations SET consumed_at=NULL,player_id=NULL WHERE false",user=api_role)
sql(f"GRANT UPDATE(reason) ON moderation_audit TO {api_role}")
try:
    start(api_env,False)
finally:
    sql(f"REVOKE UPDATE(reason) ON moderation_audit FROM {api_role}")
sql(f"GRANT UPDATE(expires_at) ON account_invitations TO {api_role}")
try:
    start(api_env,False)
finally:
    sql(f"REVOKE UPDATE(expires_at) ON account_invitations FROM {api_role}")
sql(f"GRANT UPDATE(state) ON privacy_requests TO {api_role}")
try:
    start(api_env,False)
finally:
    sql(f"REVOKE UPDATE(state) ON privacy_requests FROM {api_role}")
sql(f"GRANT INSERT(state) ON privacy_requests TO {api_role}")
try:
    start(api_env,False)
finally:
    sql(f"REVOKE INSERT(state) ON privacy_requests FROM {api_role}")
start(api_env,True)
# Fail early if the real two-UID HTTP process cannot start with the actual
# separated DB login. The longer auth suite still exercises data transfer,
# replay/publication and broker restart against a populated database.
from blob_broker import boundary
with boundary(dll,transport=False) as broker:
    config={"ConnectionStrings__Locus":api_env["ConnectionStrings__Locus"],
            "Deployment__SeparatedDatabaseRoles":"true",
            "Deployment__SeparatedObjectStore":"true"}
    with broker.api(config,"http://127.0.0.1:5089"):
        with urllib.request.urlopen("http://127.0.0.1:5089/health/ready",timeout=3) as response:
            assert response.status==200
# Run trusted fixture/CLI operations under the combined role; actual
# HTTP processes and the scheduler publication probe use dedicated logins.
# Keep the fixture's psql admin connection separate.
if "GITHUB_ENV" in os.environ:
    with open(os.environ["GITHUB_ENV"],"a",encoding="utf-8") as output:
        output.write("ConnectionStrings__Locus="+runtime["ConnectionStrings__Locus"]+"\n")
        output.write("Deployment__RestrictedDatabase=true\n")
        output.write("LOCUS_TEST_SCHEDULER_CONNECTION="+scheduler_env["ConnectionStrings__Locus"]+"\n")
        output.write("LOCUS_TEST_API_CONNECTION="+api_env["ConnectionStrings__Locus"]+"\n")
print("Restricted runtime permissions and fail-closed startup passed.")
