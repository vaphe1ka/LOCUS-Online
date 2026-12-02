"""Separated backup/archive and fail-closed restore without deployment credentials."""
import fcntl
import hashlib
import importlib.util
import os
from pathlib import Path
import subprocess
import tarfile
import tempfile

repo=Path(__file__).resolve().parents[2]
spec=importlib.util.spec_from_file_location("separated",repo/"infra/release/separated_backup.py")
module=importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

def reject(fn):
    try:
        fn()
    except (OSError,ValueError,tarfile.TarError):
        return
    raise AssertionError("Invalid backup operation accepted")

os.umask(0o077)
with tempfile.TemporaryDirectory() as temp:
    root=Path(temp)
    objects=root/"objects"
    restored=root/"restored"
    for path in (objects,restored):
        path.mkdir()
        path.chmod(0o750)
    os.environ["LOCUS_OBJECT_SHARED_GID"]=str(objects.stat().st_gid)
    data=b"immutable separated chart"
    digest=hashlib.sha256(data).hexdigest()
    shard=objects/digest[:2]
    shard.mkdir(mode=0o700)
    blob=shard/digest
    blob.write_bytes(data)
    blob.chmod(0o400)
    pending=shard/(".pending-"+"a"*32)
    pending.write_bytes(b"partial")
    backup=root/"backup"
    backup.mkdir(mode=0o700)
    # Snapshot content is validated independently of postgres/identity
    # deployment selection; actual pg_dump is tested by the host procedure.
    (backup/"postgres.dump").write_bytes(b"fixture")
    with tarfile.open(backup/"identity.tar","w") as archive:
        module.add_directory(archive,".")
    assert module.archive_objects(objects,backup/"objects.tar")=={"objects":1,"quarantined":0}
    commit="b"*40
    module.seal(backup,commit,"sha256:"+"a"*64,170000)
    assert module.verify(backup)["storage"]["objects"]==1
    with module.locked_root(objects):
        reject(lambda: module.restore_objects(backup,objects,commit))
    reject(lambda:module.restore_objects(backup,restored,"c"*40))
    assert not list(restored.iterdir())
    module.restore_objects(backup,restored,commit)
    assert (restored/digest[:2]/digest).read_bytes()==data
    assert (restored/digest[:2]/digest).stat().st_mode&0o777==0o400
    assert not (restored/digest[:2]/pending.name).exists()
    assert restored.stat().st_mode&0o777==0o750
    reject(lambda:module.restore_objects(backup,restored,commit))
    with (backup/"objects.tar").open("ab") as out:
        out.write(b"tamper")
    reject(lambda:module.verify(backup))
    blob.chmod(0o600)
    reject(lambda:module.archive_objects(objects,root/"bad.tar"))
# Client-version mismatch must fail before expensive backup I/O.
original=module.command
try:
    module.command=lambda tool,*args: (tool+" (PostgreSQL) 17.12 (Debian fixture)\n").encode()
    module.require_client_major(170012)
    reject(lambda:module.require_client_major(160000))
    module.command=lambda tool,*args: b"unexpected client output\n"
    reject(lambda:module.require_client_major(170000))
finally:
    module.command=original
print("Separated object archive, lease, digest, restore and PostgreSQL client version checks passed.")
