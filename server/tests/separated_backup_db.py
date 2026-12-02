"""Real PostgreSQL custom dump and restore using the separated backup path."""
import hashlib
import importlib.util
import os
from pathlib import Path
import shlex
import shutil
import subprocess
import sys
import tarfile
import tempfile

repo=Path(__file__).resolve().parents[2]
spec=importlib.util.spec_from_file_location("separated",repo/"infra/release/separated_backup.py")
module=importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
dll=Path(sys.argv[1]).resolve()

# CI's trusted PostgreSQL fixture, before runtime-role grants. Use a
# separate disposable restore database, never overwrite the source.
os.environ.update(PGHOST="127.0.0.1",PGPORT="5432",PGUSER="locus",PGDATABASE="locus")
os.umask(0o077)
def run(*args,env=None,expected=0):
    p=subprocess.run(args,env=env,capture_output=True,text=True,timeout=60)
    assert p.returncode==expected,(args,p.stdout,p.stderr)
    return p.stdout.strip()
def sql(statement,db="locus"):
    return run("psql","-X","-qAt","-v","ON_ERROR_STOP=1","-d",db,"-c",statement)

with tempfile.TemporaryDirectory(prefix="locus-backup-ci-") as raw:
    root=Path(raw)
    # Use the already-pulled exact server-major image, not the runner's
    # potentially older default pg_dump/pg_restore.
    version=int(sql("SHOW server_version_num"))
    assert version//10000==17
    wrappers=root/"bin"
    wrappers.mkdir()
    docker=shutil.which("docker")
    assert docker
    for tool in ("pg_dump","pg_restore"):
        command=[docker,"run","--rm","--network","host","--read-only",
                 "--user",f"{os.getuid()}:{os.getgid()}",
                 "--env","PGHOST","--env","PGPORT","--env","PGUSER","--env","PGDATABASE","--env","PGPASSWORD",
                 "--mount",f"type=bind,source={root},target={root},readonly",
                 "postgres:17",tool]
        wrapper=wrappers/tool
        wrapper.write_text("#!/bin/sh\nexec "+shlex.join(command)+' "$@"\n',encoding="utf-8")
        wrapper.chmod(0o700)
    os.environ["PATH"]=str(wrappers)+":"+os.environ["PATH"]
    objects=root/"objects"
    restored=root/"restore"
    for path in (objects,restored):
        path.mkdir()
        path.chmod(0o750)
    os.environ["LOCUS_OBJECT_SHARED_GID"]=str(objects.stat().st_gid)
    sys.path.insert(0,str(repo/"infra/release"))
    from identity_db_snapshot import capture,verified_dump,restore
    identity=root/"identity.tar"
    provider="sha256:"+"a"*64
    source_db="locus_identity_source_ci"
    restore_db="locus_identity_restore_ci"
    run("createdb",source_db)
    run("createdb",restore_db)
    try:
        # Representative persistence schema, not a substitute for the real
        # Keycloak acceptance of restored credentials and signing keys.
        sql("CREATE TABLE realm(id text PRIMARY KEY,name text NOT NULL); "
            "CREATE TABLE user_entity(id text PRIMARY KEY,realm_id text REFERENCES realm(id)); "
            "INSERT INTO realm VALUES ('realm-ci','locus'); "
            "INSERT INTO user_entity VALUES ('stable-subject-ci','realm-ci')",source_db)
        os.environ["PGDATABASE"]=source_db
        snapshot=capture(identity,provider)
        assert snapshot["users"]==1 and snapshot["realms"]==1
        with verified_dump(identity,provider) as (metadata,dump):
            assert metadata==snapshot and dump.is_file()
        try:
            restore(identity,provider)
        except ValueError:
            pass
        else:
            raise AssertionError("Identity restore accepted a populated DB")
        os.environ["PGDATABASE"]=restore_db
        assert restore(identity,provider)==snapshot
        assert sql("SELECT id FROM user_entity",restore_db)=="stable-subject-ci"
    finally:
        os.environ["PGDATABASE"]="locus"
        run("dropdb",restore_db)
        run("dropdb",source_db)
    payload=b"real database backup fixture"
    key=hashlib.sha256(payload).hexdigest()
    shard=objects/key[:2]
    shard.mkdir(mode=0o700)
    blob=shard/key
    blob.write_bytes(payload)
    blob.chmod(0o400)
    # Another real connected client must prevent capture, even if it is idle.
    other=subprocess.Popen(["psql","-X","-qAt","-v","ON_ERROR_STOP=1"],
        stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True)
    try:
        other.stdin.write("SELECT 'held';\n")
        other.stdin.flush()
        assert other.stdout.readline().strip()=="held"
        try:
            module.create(objects,root/"blocked",identity,"b"*40,provider)
        except ValueError:
            pass
        else:
            raise AssertionError("Backup accepted active PostgreSQL client")
        assert not (root/"blocked").exists()
    finally:
        other.stdin.close()
        assert other.wait(timeout=10)==0
    destination=root/"bundle"
    manifest=module.create(objects,destination,identity,"b"*40,"fixture")
    assert manifest["postgresVersionNum"]==int(sql("SHOW server_version_num"))
    assert module.verify(destination)==manifest
    module.restore_objects(destination,restored,"b"*40)
    assert (restored/key[:2]/key).read_bytes()==payload
    assert (restored/key[:2]/key).stat().st_mode&0o777==0o400
    assert not (restored/module.MARKER).exists()
    # Backend fail-closed guard is exercised with a real marker.
    marker=restored/module.MARKER
    marker.write_text("interrupted restore")
    store_env=dict(os.environ,LOCUS_OBJECT_ROOT=str(restored))
    run("dotnet",str(dll),"object","inventory",env=store_env,expected=1)
    marker.unlink()
    run("dotnet",str(dll),"object","inventory",env=store_env)
    db="locus_restore_ci"
    run("createdb",db)
    try:
        run("pg_restore","-w","--no-owner","--no-privileges","--exit-on-error",
            "--single-transaction","-d",db,str(destination/"postgres.dump"))
        assert sql("SELECT version||':'||checksum FROM schema_migrations ORDER BY version",db)==sql(
            "SELECT version||':'||checksum FROM schema_migrations ORDER BY version")
        env=dict(os.environ,ConnectionStrings__Locus=
                 os.environ["ConnectionStrings__Locus"].replace("Database=locus;","Database="+db+";"))
        run("dotnet",str(dll),"migrate",env=env)
    finally:
        run("dropdb",db)
print("Actual PostgreSQL backup/restore, active-client denial and object restore marker passed.")
