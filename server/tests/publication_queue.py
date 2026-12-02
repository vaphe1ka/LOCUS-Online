"""Durable queue admission, execution, fail-closed recovery and ownership."""
import concurrent.futures
import fcntl
import hashlib
import json
import os
import signal
from pathlib import Path
import subprocess
import sys
import time
import uuid

dll, root = map(lambda s: Path(s).resolve(), sys.argv[1:3])
stage = root / "stage"
inputs = root / "queue-input"
inputs.mkdir(mode=0o700)
for file in stage.iterdir():
    file.unlink()
store = root / "objects"
env = dict(os.environ, LOCUS_OBJECT_ROOT=str(store))
owner = "00000000-0000-0000-0000-000000000011"
other = "00000000-0000-0000-0000-000000000012"
disabled = "00000000-0000-0000-0000-000000000013"

def invoke(*args, expected=0, custom_env=None):
    p = subprocess.run(["dotnet", str(dll), *map(str, args)], env=custom_env or env,
                       capture_output=True, text=True, timeout=500)
    assert p.returncode == expected, (args, p.returncode, p.stdout, p.stderr)
    if expected:
        assert not p.stdout
        return None
    return json.loads(p.stdout)

def sql(statement):
    p = subprocess.run(["psql", "-X", "-qAt", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1",
                        "-U", "locus", "-d", "locus", "-c", statement],
                       capture_output=True, text=True, timeout=30)
    assert p.returncode == 0, p.stderr
    return p.stdout.strip()

def put(path):
    data = path.read_bytes()
    digest = hashlib.sha256(data).hexdigest()
    invoke("object", "put", path, digest, len(data))
    return digest, len(data)

def enqueue(player, request, blob, expected=0):
    return invoke("publication-queue", "enqueue", player, request, *blob, expected=expected)

def run(expected=0):
    return invoke("publication-queue", "run-one", stage, inputs, expected=expected)

def recover(job):
    return invoke("publication-queue", "recover", job["id"], stage, inputs, "--reconciled")

good = put(root / "prepared.locuspack")
bad = put(root / "invalid-timing.locuspack")
req = str(uuid.uuid4())
first = enqueue(owner, req, good)
assert first["state"] == "queued" and first["runs"] == 0
assert enqueue(owner, req, good) == first
enqueue(owner, req, bad, expected=1)
enqueue(disabled, req, good, expected=1)
# Concurrent admission has only one remaining per-owner slot.
requests = [str(uuid.uuid4()) for _ in range(4)]
def attempt(request):
    p = subprocess.run(["dotnet", str(dll), "publication-queue", "enqueue", owner,
                        request, good[0], str(good[1])], env=env,
                       capture_output=True, text=True, timeout=60)
    assert p.returncode in (0, 1), p.stderr
    return json.loads(p.stdout) if p.returncode == 0 else None
with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
    admitted = [job for job in pool.map(attempt, requests) if job]
assert len(admitted) == 1
second = admitted[0]
third = enqueue(other, req, bad)
assert third["id"] != first["id"]
assert sql("SELECT count(*) FROM publication_jobs WHERE state='queued'") == "3"

# The operational snapshot includes all eight buckets, including zeros,
# without requiring an idle workspace or exposing individual job IDs.
def queue_bucket(status, kind, state):
    return next(b for b in status["queues"] if b["kind"] == kind and b["state"] == state)

status = invoke("queues", "status")
assert len(status["queues"]) == 8
assert status["storageCapacityBytes"] >= status["storageFreeBytes"] > 0
assert status["snapshotUtc"] and status["rankingRefreshedUtc"]
queued = queue_bucket(status, "publication", "queued")
assert queued["count"] == 3 and queued["logicalBytes"] == 2*good[1] + bad[1]
assert queued["oldestActivityUtc"]
empty = queue_bucket(status, "publication", "running")
assert empty["count"] == empty["logicalBytes"] == 0 and empty["oldestActivityUtc"] is None
assert queued["unknownActivityCount"] == 0
assert status["storageReserveBytes"] >= 64*1024*1024
def check(expected, custom_env=None):
    proc=subprocess.run(["dotnet",str(dll),"queues","check"],env=custom_env or env,
                        capture_output=True,text=True,timeout=30)
    assert proc.returncode==expected,(proc.stdout,proc.stderr)
    return json.loads(proc.stdout)
# CI disk sizes may vary, so force a low-capacity warning using the
# documented reserve instead of consuming the actual filesystem.
forced=dict(env,LOCUS_OBJECT_RESERVE_BYTES=str(status["storageCapacityBytes"]+1))
probe=check(2,forced)
assert not probe["ok"] and any(a["code"]=="objectCapacityLow" for a in probe["alerts"])
assert probe["resources"]["logicalCpusAvailable"]>=1
sql(f"UPDATE publication_jobs SET queued_at=now()-interval '10 minutes' WHERE id='{first['id']}'")
try:
    probe=check(2)
    assert any(a["code"]=="queueAgeHigh" and a["kind"]=="publication" for a in probe["alerts"])
    # The textfile exporter preserves threshold breaches as metric data,
    # emits a bounded fixed label set, and never exposes the job identities.
    proc=subprocess.run(["dotnet",str(dll),"queues","metrics"],env=forced,
                        capture_output=True,text=True,timeout=30)
    assert proc.returncode==0,(proc.stdout,proc.stderr)
    metrics=proc.stdout.splitlines()
    assert len(metrics)<100 and all(j["id"] not in proc.stdout for j in (first,second,third))
    assert 'locus_operational_ok 0' in metrics
    assert 'locus_operational_alerts{code="objectCapacityLow"} 1' in metrics
    assert 'locus_operational_alerts{code="queueAgeHigh"} 1' in metrics
    assert 'locus_queue_jobs{kind="publication",state="queued"} 3' in metrics
    assert 'locus_queue_jobs{kind="replay",state="running"} 0' in metrics
    assert not any(line.startswith('locus_queue_oldest_activity_timestamp_seconds{kind="replay",state="running"}') for line in metrics)
finally:
    sql(f"UPDATE publication_jobs SET queued_at=now() WHERE id='{first['id']}'")


result = run()
assert result["id"] == first["id"] and result["state"] == "succeeded" and result["runs"] == 1
assert enqueue(owner, req, good) == result
assert result["publicationId"] == sql(f"""SELECT p.id FROM map_publications p JOIN song_sets s ON s.id=p.set_id
 WHERE s.owner_id='{owner}' AND p.archive_sha256='{good[0]}'""")
assert not list(stage.iterdir()) and not list(inputs.iterdir())

# A disabled owner is rejected before launching a worker.
sql(f"UPDATE players SET active=false WHERE id='{owner}'")
try:
    result = run()
    assert result["id"] == second["id"] and result["state"] == "rejected"
finally:
    sql(f"UPDATE players SET active=true WHERE id='{owner}'")
result = run()
assert result["id"] == third["id"] and result["state"] == "rejected"
assert not list(stage.iterdir()) and not list(inputs.iterdir())
assert run()["state"] == "idle"

# A lost DB advisory lock cannot permit a second process to use an
# already-owned local workspace. Directory flock leaves no input files.
fd = os.open(inputs, os.O_RDONLY | os.O_DIRECTORY)
try:
    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    run(expected=1)
    assert not list(inputs.iterdir())
finally:
    os.close(fd)

# Missing/corrupt input leaves a durable running slot, not a blind retry.
raw = root / "queue-raw"
raw.write_bytes(b"not a locus package")
blob = put(raw)
interrupted = enqueue(owner, str(uuid.uuid4()), blob)
waiting = enqueue(other, str(uuid.uuid4()), good)
path = store / blob[0][:2] / blob[0]
backup = root / "queue-raw-backup"
path.rename(backup)
run(expected=1)
assert sql(f"SELECT state||':'||runs FROM publication_jobs WHERE id='{interrupted['id']}'") == "running:1"
status = invoke("queues", "status")
assert queue_bucket(status, "publication", "running")["count"] == 1
assert queue_bucket(status, "publication", "queued")["count"] == 1
run(expected=1)
assert sql(f"SELECT state FROM publication_jobs WHERE id='{waiting['id']}'") == "queued"
# No orphan was started because verification failed before creating input.
assert not list(stage.iterdir()) and not list(inputs.iterdir())
# Recovery must also reject a nonempty work directory or a leftover container.
marker = inputs / "leftover"
marker.write_bytes(b"operator must reconcile")
invoke("publication-queue", "recover", interrupted["id"], stage, inputs, "--reconciled", expected=1)
marker.unlink()
orphan = subprocess.check_output(["docker", "create", "--label", "org.locus.worker=1",
                                  env["LOCUS_WORKER_IMAGE"]], text=True).strip()
try:
    invoke("publication-queue", "recover", interrupted["id"], stage, inputs, "--reconciled", expected=1)
finally:
    subprocess.run(["docker", "rm", "-f", orphan], check=True)
assert recover(interrupted)["state"] == "queued"
run(expected=1)
assert recover(interrupted)["runs"] == 2
run(expected=1)
assert recover(interrupted)["state"] == "failed"
backup.rename(path)
result = run()
assert result["id"] == waiting["id"] and result["state"] == "succeeded"
assert run()["state"] == "idle"
assert invoke("queues", "cycle", stage, inputs)["state"] == "idle"

# Supervisor recovery handles an interrupted copy, even a zero-length
# file, but cannot steal local ownership or ignore unknown input entries.
automatic = enqueue(owner, str(uuid.uuid4()), good)
sql(f"UPDATE publication_jobs SET state='running',runs=1 WHERE id='{automatic['id']}'")
(inputs / "input.locuspack").touch(mode=0o600)
(stage / "partial.json").write_bytes(b"partial")
marker = inputs / "unknown"
marker.write_bytes(b"keep")
invoke("queues", "reconcile", stage, inputs, expected=1)
assert marker.exists() and (stage / "partial.json").exists()
assert sql(f"SELECT state FROM publication_jobs WHERE id='{automatic['id']}'") == "running"
marker.unlink()
fd = os.open(stage, os.O_RDONLY | os.O_DIRECTORY)
try:
    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    invoke("queues", "reconcile", stage, inputs, expected=1)
finally:
    os.close(fd)
assert invoke("queues", "reconcile", stage, inputs)["publications"] == 1
assert not list(stage.iterdir()) and not list(inputs.iterdir())
assert sql(f"SELECT state||':'||runs FROM publication_jobs WHERE id='{automatic['id']}'") == "queued:1"
assert run()["state"] == "succeeded"
assert invoke("queues", "reconcile", stage, inputs)["publications"] == 0

terminal = enqueue(owner, str(uuid.uuid4()), good)
sql(f"UPDATE publication_jobs SET state='running',runs=3 WHERE id='{terminal['id']}'")
assert invoke("queues", "reconcile", stage, inputs)["publications"] == 1
assert sql(f"SELECT state FROM publication_jobs WHERE id='{terminal['id']}'") == "failed"
assert run()["state"] == "idle"
# A crashed HTTP reservation is retried conservatively, even if an object
# with the same digest exists. No recovery while any writer holds the root.
upload = enqueue(owner, str(uuid.uuid4()), good)
sql(f"UPDATE publication_jobs SET state='uploading',http_ingress=true,upload_runs=1 WHERE id='{upload['id']}'")
fd = os.open(store, os.O_RDONLY | os.O_DIRECTORY)
try:
    fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
    assert invoke("queues", "reconcile-ingress", stage, inputs)["busy"]
    assert sql(f"SELECT state FROM publication_jobs WHERE id='{upload['id']}'") == "uploading"
finally:
    os.close(fd)
recovered = invoke("queues", "reconcile-ingress", stage, inputs)
assert not recovered["busy"] and recovered["publications"] == 1
assert sql(f"SELECT state||':'||upload_runs FROM publication_jobs WHERE id='{upload['id']}'") == "retryable:1"
assert queue_bucket(invoke("queues", "status"), "publication", "retryable")["count"] >= 1
assert invoke("queues", "reconcile-ingress", stage, inputs)["publications"] == 0
# Reference audit protects every historical/terminal reference, but also
# identifies missing required bytes without treating failed ingress as corruption.
before = invoke("object", "reference-audit")
assert not before["busy"]
orphan_path = root / "reference-audit-blob"
orphan_path.write_bytes(uuid.uuid4().bytes)
orphan_blob = put(orphan_path)
after = invoke("object", "reference-audit")
assert after["unreferencedObjects"] == before["unreferencedObjects"] + 1
referenced = enqueue(owner, str(uuid.uuid4()), orphan_blob)
after_ref = invoke("object", "reference-audit")
assert after_ref["unreferencedObjects"] == before["unreferencedObjects"]
assert after_ref["referencedObjects"] == before["referencedObjects"] + 1
blob_path = store / orphan_blob[0][:2] / orphan_blob[0]
backup = root / "reference-audit-backup"
blob_path.rename(backup)
try:
    missing = invoke("object", "reference-audit")
    assert missing["missingRequired"] == after_ref["missingRequired"] + 1
finally:
    backup.rename(blob_path)
assert run()["id"] == referenced["id"]
assert sql(f"SELECT state FROM publication_jobs WHERE id='{referenced['id']}'") == "rejected"
retained = invoke("object", "reference-audit")
assert retained["referencedObjects"] == after_ref["referencedObjects"]
assert blob_path.exists()

# Legacy replay records have a digest but no recorded byte length. Their
# existing bytes are still references, not unowned GC candidates.
legacy_path = root / "legacy-replay-audit"
legacy_path.write_bytes(uuid.uuid4().bytes)
legacy_digest, legacy_bytes = put(legacy_path)
legacy_id = str(uuid.uuid4())
legacy_revision = sql("SELECT id FROM revisions ORDER BY id LIMIT 1")
legacy_baseline = invoke("object", "reference-audit")
sql(f"""INSERT INTO attempts(id,player_id,revision_id,idempotency_key,rate_percent,
    mod_flags,mod_seed,judgement_version,replay_key,replay_sha256,received_at,state)
    VALUES ('{legacy_id}','{owner}','{legacy_revision}','{uuid.uuid4()}',100,0,0,1,
    'sha256/{legacy_digest}','{legacy_digest}',now(),'legacy')""")
legacy_object = store / legacy_digest[:2] / legacy_digest
legacy_backup = root / "legacy-replay-backup"
try:
    legacy_ref = invoke("object", "reference-audit")
    assert legacy_ref["referencedObjects"] == legacy_baseline["referencedObjects"] + 1
    assert legacy_ref["unreferencedObjects"] == legacy_baseline["unreferencedObjects"] - 1
    assert legacy_ref["sizeMismatches"] == legacy_baseline["sizeMismatches"]
    legacy_object.rename(legacy_backup)
    missing_legacy = invoke("object", "reference-audit")
    assert missing_legacy["missingRequired"] == legacy_ref["missingRequired"]
    assert missing_legacy["missingOptional"] == legacy_ref["missingOptional"] + 1
finally:
    if legacy_backup.exists():
        legacy_backup.rename(legacy_object)
    sql(f"DELETE FROM attempts WHERE id='{legacy_id}'")
    legacy_object.unlink()

# Quarantine only unreferenced aged bytes, and never sweep until the
# independent quarantine grace has elapsed. The old timestamp is a fixture.
gc_source = root / "gc-orphan"
gc_source.write_bytes(uuid.uuid4().bytes)
gc_hash, gc_bytes = put(gc_source)
gc_path = store / gc_hash[:2] / gc_hash
os.utime(gc_path, (time.time()-172800, time.time()-172800))
gc_dry = invoke("object","quarantine-orphans")
assert not gc_dry["blocked"] and gc_dry["eligible"] >= 1 and gc_dry["changed"] == 0
assert gc_path.exists()
gc_apply = invoke("object","quarantine-orphans","--apply")
assert not gc_apply["blocked"] and gc_apply["changed"] >= 1 and not gc_path.exists()
quarantined = list(gc_path.parent.glob(".quarantine-"+gc_hash+"-*"))
assert len(quarantined) == 1
assert invoke("object","inventory")["quarantined"] >= 1
assert invoke("object","sweep-orphans")["eligible"] == 0
assert invoke("object","restore-orphan",gc_hash)["bytes"] == gc_bytes
assert gc_path.read_bytes() == gc_source.read_bytes() and not quarantined[0].exists()
# Re-quarantine and age the quarantine timestamp, not the file mtime.
os.utime(gc_path, (time.time()-172800, time.time()-172800))
assert invoke("object","quarantine-orphans","--apply")["changed"] >= 1
quarantined = next(gc_path.parent.glob(".quarantine-"+gc_hash+"-*"))
old_ticks = int((time.time()-8*86400)*10_000_000) + 621355968000000000
aged = gc_path.parent / f".quarantine-{gc_hash}-{old_ticks:019d}"
quarantined.rename(aged)
assert invoke("object","sweep-orphans")["eligible"] >= 1 and aged.exists()
# A newly retained optional reference must protect quarantined bytes,
# even though the canonical object is absent.
guard_id = str(uuid.uuid4())
sql(f"""INSERT INTO attempts(id,player_id,revision_id,idempotency_key,rate_percent,
    mod_flags,mod_seed,judgement_version,replay_key,replay_sha256,received_at,state)
    VALUES ('{guard_id}','{owner}','{legacy_revision}','{uuid.uuid4()}',100,0,0,1,
    'sha256/{gc_hash}','{gc_hash}',now(),'legacy')""")
try:
    protected = invoke("object","sweep-orphans","--apply")
    assert protected["protectedQuarantine"] >= 1 and aged.exists()
finally:
    sql(f"DELETE FROM attempts WHERE id='{guard_id}'")
# Missing required bytes block the whole mutation.
live_hash, live_size = good
live_path = store / live_hash[:2] / live_hash
live_backup = root / "gc-live-backup"
live_path.rename(live_backup)
try:
    blocked = invoke("object","sweep-orphans","--apply")
    assert blocked["blocked"] and blocked["changed"] == 0 and aged.exists()
finally:
    live_backup.rename(live_path)
swept = invoke("object","sweep-orphans","--apply")
assert not swept["blocked"] and swept["changed"] >= 1 and swept["changedBytes"] >= gc_bytes
assert not aged.exists() and not gc_path.exists()
# Atomic private file admission protects the put-to-reference interval.
atomic_source = root / "atomic-enqueue-file"
atomic_source.write_bytes(uuid.uuid4().bytes)
atomic_hash = hashlib.sha256(atomic_source.read_bytes()).hexdigest()
atomic_job = invoke("publication-queue","enqueue-file",owner,str(uuid.uuid4()),
                    atomic_source,atomic_hash,atomic_source.stat().st_size)
assert atomic_job["state"] == "queued"
assert run()["id"] == atomic_job["id"]
# Raw receipt retention does not delete files or terminal identities.
sql(f"UPDATE publication_jobs SET finished_at=now()-interval '8 days' WHERE id='{referenced['id']}'")
sql(f"UPDATE publication_jobs SET created_at=now()-interval '4 days' WHERE id='{upload['id']}'")
fd = os.open(store, os.O_RDONLY | os.O_DIRECTORY)
try:
    fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
    assert invoke("object","release-raw","--apply")["busy"]
finally:
    os.close(fd)
dry = invoke("object","release-raw")
assert dry["releasePublications"]["count"] >= 1 and dry["expirePublications"]["count"] >= 1
assert sql(f"SELECT count(*) FROM publication_jobs WHERE id='{referenced['id']}' AND raw_released_at IS NULL") == "1"
assert sql(f"SELECT state FROM publication_jobs WHERE id='{upload['id']}'") == "retryable"
released = invoke("object","release-raw","--apply")
assert released["releasePublications"]["count"] >= 1 and released["expirePublications"]["count"] >= 1
assert sql(f"SELECT count(*) FROM publication_jobs WHERE id='{referenced['id']}' AND raw_released_at IS NOT NULL AND state='rejected'") == "1"
assert sql(f"SELECT count(*) FROM publication_jobs WHERE id='{upload['id']}' AND state='failed' AND raw_released_at IS NULL") == "1"
assert blob_path.exists() and live_path.exists()
os.utime(blob_path,(time.time()-172800,time.time()-172800))
assert invoke("object","quarantine-orphans","--apply")["changed"] >= 1
assert not blob_path.exists() and live_path.exists()
assert sql(f"SELECT archive_sha256 FROM publication_jobs WHERE id='{referenced['id']}'") == orphan_blob[0]
# Retry expiry starts terminal grace independently of issue time.
raw_path = root / "failed-replay-retention"
raw_path.write_bytes(uuid.uuid4().bytes)
raw_hash, raw_bytes = put(raw_path)
attempt_id = str(uuid.uuid4())
sql(f"""INSERT INTO attempts(id,player_id,revision_id,idempotency_key,rate_percent,
    mod_flags,mod_seed,judgement_version,replay_key,replay_sha256,received_at,state,
    issued_at,expires_at,difficulty_version,performance_version,replay_bytes,upload_runs)
    VALUES ('{attempt_id}','{owner}','{legacy_revision}','{uuid.uuid4()}',100,0,0,1,
    'sha256/{raw_hash}','{raw_hash}',NULL,'retryable',now()-interval '4 days',
    now()-interval '1 day',7,4,{raw_bytes},1)""")
try:
    assert invoke("object","release-raw","--apply")["expireReplays"]["count"] >= 1
    assert sql(f"SELECT count(*) FROM attempts WHERE id='{attempt_id}' AND state='failed' AND terminal_failure_at IS NOT NULL AND raw_released_at IS NULL") == "1"
    sql(f"UPDATE attempts SET terminal_failure_at=now()-interval '8 days' WHERE id='{attempt_id}'")
    assert invoke("object","release-raw")["releaseReplays"]["count"] >= 1
    assert invoke("object","release-raw","--apply")["releaseReplays"]["count"] >= 1
    assert sql(f"SELECT count(*) FROM attempts WHERE id='{attempt_id}' AND state='failed' AND raw_released_at IS NOT NULL") == "1"
    assert (store / raw_hash[:2] / raw_hash).exists()
finally:
    sql(f"DELETE FROM attempts WHERE id='{attempt_id}'")
# SIGTERM is the normal systemd stop signal. Fence publication writes,
# not the shared ranking/ingress advisory lock: startup ingress maintenance
# also needs that lock before any job can be claimed. A SHARE table lock
# permits reads but blocks the unconditional song-set upsert (including
# digest reuse, which may never write map_publications). Wait for the real
# blocked write before signaling; drain the first claim and leave the second queued.
draining = enqueue(owner,str(uuid.uuid4()),good)
next_job = enqueue(owner,str(uuid.uuid4()),good)
locker = subprocess.Popen(["psql","-X","-qAt","-v","ON_ERROR_STOP=1",
    "-h","127.0.0.1","-U","locus","-d","locus"],stdin=subprocess.PIPE,
    stdout=subprocess.PIPE,text=True)
supervisor=None
try:
    locker.stdin.write("BEGIN; LOCK TABLE song_sets IN SHARE MODE; SELECT 'held';\n")
    locker.stdin.flush()
    assert locker.stdout.readline().strip()=="held"
    supervisor=subprocess.Popen(["dotnet",str(dll),"queues","run",str(stage),str(inputs)],
        env=env,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True)
    deadline=time.monotonic()+50
    while time.monotonic()<deadline:
        if supervisor.poll() is not None:
            raise AssertionError(("Supervisor exited before claim", supervisor.communicate()))
        if (sql(f"SELECT state FROM publication_jobs WHERE id='{draining['id']}'")=="running"
                and sql("SELECT count(*) FROM pg_locks WHERE relation='song_sets'::regclass "
                        "AND mode='RowExclusiveLock' AND NOT granted")!="0"):
            break
        time.sleep(.15)
    else:
        raise AssertionError("Supervisor did not reach blocked publication commit")
    supervisor.send_signal(signal.SIGTERM)
    time.sleep(.5)
    if supervisor.poll() is not None:
        raise AssertionError(("Supervisor exited before releasing commit fence",supervisor.communicate()))
    locker.stdin.write("COMMIT; SELECT 'released';\n")
    locker.stdin.flush()
    assert locker.stdout.readline().strip()=="released"
    out,err=supervisor.communicate(timeout=90)
    assert supervisor.returncode==0,(out,err)
    assert any(json.loads(line).get("state")=="supervisor-ready" for line in out.splitlines())
    assert sql(f"SELECT state FROM publication_jobs WHERE id='{draining['id']}'")=="succeeded"
    assert sql(f"SELECT state||':'||runs FROM publication_jobs WHERE id='{next_job['id']}'")=="queued:0"
    assert not list(stage.iterdir()) and not list(inputs.iterdir())
finally:
    if locker.poll() is None:
        locker.terminate();locker.wait(timeout=10)
    if supervisor is not None and supervisor.poll() is None:
        supervisor.kill();supervisor.wait(timeout=10)
assert run()["id"]==next_job["id"]
# Idle stop must also be successful and release the supervisor promptly.
with subprocess.Popen(["dotnet",str(dll),"queues","run",str(stage),str(inputs)],
        env=env,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True) as idle:
    try:
        assert json.loads(idle.stdout.readline())["state"]=="supervisor-ready"
        idle.send_signal(signal.SIGTERM)
        out,err=idle.communicate(timeout=15)
        assert idle.returncode==0,(out,err)
    finally:
        if idle.poll() is None:
            idle.kill();idle.wait(timeout=10)
# An unbound DB must not persist the selection of a dirty/unusable daemon.
# Simulate a fresh binding in this isolated fixture with no running jobs.
assert sql("SELECT mode FROM worker_daemon_binding WHERE singleton")=="rootful"
sql("UPDATE worker_daemon_binding SET mode=NULL WHERE singleton")
orphan = subprocess.check_output(["docker", "create", "--label", "org.locus.worker=1",
                                  env["LOCUS_WORKER_IMAGE"]], text=True).strip()
try:
    invoke("queues","cycle",stage,inputs,expected=1)
    assert sql("SELECT mode IS NULL FROM worker_daemon_binding WHERE singleton")=="t"
finally:
    subprocess.run(["docker","rm","-f",orphan],check=True)
assert invoke("queues","cycle",stage,inputs)["state"]=="idle"

# Simulate a persisted previous rootless profile while CI uses rootful.
# Automatic claims/reconciliation must not cross daemon profiles.
assert sql("SELECT mode FROM worker_daemon_binding WHERE singleton")=="rootful"
sql("UPDATE worker_daemon_binding SET mode='rootless' WHERE singleton")
invoke("queues","cycle",stage,inputs,expected=1)
invoke("queues","reconcile",stage,inputs,expected=1)
invoke("queues","rebind-daemon",stage,inputs,"rootful","--offline",expected=1)
blocked=enqueue(owner,str(uuid.uuid4()),good)
sql(f"UPDATE publication_jobs SET state='running',runs=1 WHERE id='{blocked['id']}'")
invoke("queues","rebind-daemon",stage,inputs,"rootless","--offline",expected=1)
assert sql("SELECT mode FROM worker_daemon_binding WHERE singleton")=="rootless"
# This fixture, unlike a real interrupted claim, never launched a container.
sql(f"UPDATE publication_jobs SET state='queued' WHERE id='{blocked['id']}'")
assert invoke("queues","rebind-daemon",stage,inputs,"rootless","--offline")=={"previous":"rootless","mode":"rootful"}
assert run()["id"]==blocked["id"]
# CI provisions two separate database logins. Verify a real publication
# runs under the worker profile while the HTTP and combined logins are
# rejected before claiming anything when separation is required.
if "LOCUS_TEST_SCHEDULER_CONNECTION" in env:
    scheduler_env = dict(env,ConnectionStrings__Locus=env["LOCUS_TEST_SCHEDULER_CONNECTION"],
                         Deployment__SeparatedDatabaseRoles="true")
    api_env = dict(scheduler_env,ConnectionStrings__Locus=env["LOCUS_TEST_API_CONNECTION"])
    separated_job = enqueue(owner,str(uuid.uuid4()),good)
    invoke("queues","cycle",stage,inputs,expected=1,custom_env=api_env)
    invoke("queues","cycle",stage,inputs,expected=1,
           custom_env=dict(env,Deployment__SeparatedDatabaseRoles="true"))
    assert sql(f"SELECT state||':'||runs FROM publication_jobs WHERE id='{separated_job['id']}'")=="queued:0"
    completed = invoke("queues","cycle",stage,inputs,custom_env=scheduler_env)
    assert completed["id"]==separated_job["id"] and completed["state"]=="succeeded"
    assert not list(stage.iterdir()) and not list(inputs.iterdir())
    assert invoke("queues","cycle",stage,inputs,custom_env=scheduler_env)["state"]=="idle"

print("Durable publication queue, SIGTERM drain and daemon binding passed.")
