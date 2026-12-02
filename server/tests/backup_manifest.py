"""Backup integrity checks without Docker or real credentials."""
import hashlib
import importlib.util
import io
import os
from pathlib import Path
import tarfile
import tempfile

repo = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("backup_bundle", repo / "infra/dev/backup_bundle.py")
backup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(backup)

def reject(fn):
    try:
        fn()
    except (ValueError, OSError, tarfile.TarError):
        return
    raise AssertionError("Invalid backup was accepted")

def member(archive, name, data=None, mode=0o700):
    entry = tarfile.TarInfo(name)
    entry.mode = mode
    if data is None:
        entry.type = tarfile.DIRTYPE
        archive.addfile(entry)
    else:
        entry.size = len(data)
        archive.addfile(entry, io.BytesIO(data))

with tempfile.TemporaryDirectory() as tmp:
    root = Path(tmp).resolve()
    for name in ("postgres.dump", "identity.tar", "bootstrap.tar"):
        path = root / name
        path.write_bytes(b"fixture")
        path.chmod(0o600)
    objects = root / "objects.tar"
    data = b"immutable chart bytes"
    key = hashlib.sha256(data).hexdigest()
    def write_objects(payload, name=key):
        with tarfile.open(objects, "w") as archive:
            member(archive, ".")
            member(archive, key[:2])
            member(archive, key[:2]+"/"+name, payload, 0o400)
        objects.chmod(0o600)
    write_objects(b"wrong bytes")
    reject(lambda: backup.check_objects(objects))
    write_objects(data, "../escape")
    reject(lambda: backup.check_objects(objects))
    write_objects(data, ".quarantine-" + key + "-0639000000000000000")
    assert backup.check_objects(objects) == {"objects": 0, "quarantined": 1}
    write_objects(data)
    image = "sha256:" + "a"*64
    backup.seal(root, "b"*40, "/private/stand", image, image)
    assert backup.verify(root)["objects"] == 1
    reject(lambda: backup.seal(root, "b"*40, "/private/stand", image, image))
    p = root / "postgres.dump"
    p.write_bytes(b"changed")
    reject(lambda: backup.verify(root))
    p.write_bytes(b"fixture")
    p.chmod(0o644)
    reject(lambda: backup.verify(root))
    p.chmod(0o600)
    assert backup.verify(root)["ok"]
    p.unlink()
    p.symlink_to(root / "identity.tar")
    reject(lambda: backup.verify(root))
print("Private backup manifest and object integrity passed.")
