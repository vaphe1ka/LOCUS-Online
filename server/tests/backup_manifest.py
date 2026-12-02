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
    path = root / "postgres.dump"
    path.write_bytes(b"fixture")
    path.chmod(0o600)
    with tarfile.open(root / "identity.tar", "w") as archive:
        member(archive, ".")
        member(archive, "state", b"fixture", 0o600)
    (root / "identity.tar").chmod(0o600)
    subject = "00000000-0000-0000-0000-000000000001"
    config = {
        "LOCUS_DEV_DB_PASSWORD": "a"*48,
        "LOCUS_IDENTITY_ADMIN": "local-admin",
        "LOCUS_IDENTITY_PASSWORD": "secret",
        "LOCUS_IDENTITY_TLS_DIR": "/old/identity",
        "LOCUS_DEV_REALM_FILE": "/old/identity/realm.json",
        "LOCUS_DEV_API_CERT": "/old/api/tls.crt",
        "LOCUS_DEV_API_KEY": "/old/api/tls.key",
        "LOCUS_DEV_SUBJECT": subject,
        "LOCUS_DEV_DEMO_REQUEST": "00000000-0000-0000-0000-000000000002",
    }
    env = "".join(f"export {k}={v}\n" for k,v in config.items()).encode()
    with tarfile.open(root / "bootstrap.tar", "w") as archive:
        member(archive, ".")
        member(archive, "identity")
        member(archive, "api")
        member(archive, "identity/realm.json", b"{}", 0o600)
        member(archive, "identity/tls.key", b"key", 0o600)
        member(archive, "api/tls.crt", b"cert", 0o600)
        member(archive, "api/tls.key", b"key", 0o600)
        member(archive, "env.sh", env, 0o600)
        member(archive, "generated", b"1\n", 0o600)
    (root / "bootstrap.tar").chmod(0o600)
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
    with tempfile.TemporaryDirectory() as restored:
        restored = Path(restored).resolve()
        reject(lambda: backup.restore_files(root, restored, "c"*40))
        assert not list(restored.iterdir())
        assert backup.restore_files(root, restored, "b"*40)["subject"] == subject
        obj = restored / "objects" / key[:2] / key
        assert obj.read_bytes() == data and obj.stat().st_mode & 0o777 == 0o400
        text = (restored / "bootstrap/env.sh").read_text()
        assert str(restored / "bootstrap/api/tls.key") in text and "/old/" not in text
        reject(lambda: backup.restore_files(root, restored, "b"*40))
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
