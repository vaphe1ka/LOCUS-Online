"""Seal and verify a private offline playtest backup. Never extract archives."""
import datetime
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
import sys
import tarfile

FILES = ("postgres.dump", "identity.tar", "objects.tar", "bootstrap.tar")
MANIFEST = "manifest.json"
CHUNK = 1024 * 1024
MAX_BLOB = 320 * 1024 * 1024
MAX_ENTRIES = 1_000_257

def private_root(root):
    root = Path(root)
    if not root.is_absolute() or root.resolve() != root:
        raise ValueError("Noncanonical backup directory")
    info = root.lstat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid() or stat.S_IMODE(info.st_mode) != 0o700:
        raise ValueError("Backup directory must be owner-only")
    return root

def private_file(path):
    info = path.lstat()
    if (not stat.S_ISREG(info.st_mode) or info.st_nlink != 1 or info.st_uid != os.getuid()
            or stat.S_IMODE(info.st_mode) != 0o600 or info.st_size <= 0):
        raise ValueError("Invalid private backup file")
    return info.st_size

def digest_stream(stream):
    digest = hashlib.sha256()
    total = 0
    while chunk := stream.read(CHUNK):
        total += len(chunk)
        digest.update(chunk)
    return {"bytes": total, "sha256": digest.hexdigest()}

def digest_file(path):
    expected = private_file(path)
    with path.open("rb") as stream:
        result = digest_stream(stream)
    if result["bytes"] != expected:
        raise ValueError("Backup file changed during verification")
    return result

def check_objects(path):
    # Validate canonical/quarantine bytes in the archived snapshot itself.
    # No extraction, path traversal, hardlinks or symlinks are permitted.
    seen = set()
    objects = quarantined = 0
    with tarfile.open(path, "r|") as archive:
        for member in archive:
            if len(seen) >= MAX_ENTRIES:
                raise ValueError("Object archive entry budget exceeded")
            name = PurePosixPath(member.name)
            parts = name.parts
            if name.is_absolute() or ".." in parts or name in seen:
                raise ValueError("Unexpected object archive path")
            seen.add(name)
            if member.isdir():
                if parts and (len(parts) != 1 or not re.fullmatch(r"[a-f0-9]{2}", parts[0])):
                    raise ValueError("Unexpected object archive directory")
                if member.mode & 0o7777 != 0o700:
                    raise ValueError("Nonprivate object directory in archive")
                continue
            if len(parts) != 2 or not re.fullmatch(r"[a-f0-9]{2}", parts[0]):
                raise ValueError("Unexpected object archive entry")
            key = parts[1]
            quarantine = re.fullmatch(r"\.quarantine-([a-f0-9]{64})-([0-9]{19})", key)
            if quarantine:
                key = quarantine[1]
                if not 0 < int(quarantine[2]) <= 3155378975999999999:
                    raise ValueError("Invalid quarantine timestamp")
                quarantined += 1
            else:
                objects += 1
            if (not re.fullmatch(r"[a-f0-9]{64}", key) or not key.startswith(parts[0])
                    or not member.isfile() or member.mode & 0o7777 != 0o400
                    or not 0 < member.size <= MAX_BLOB):
                raise ValueError("Invalid object archive member")
            with archive.extractfile(member) as stream:
                actual = digest_stream(stream)
            if actual != {"bytes": member.size, "sha256": key}:
                raise ValueError("Object archive digest mismatch")
    if PurePosixPath(".") not in seen:
        raise ValueError("Missing object archive root")
    return {"objects": objects, "quarantined": quarantined}

def inspect(root):
    result = {name: digest_file(root / name) for name in FILES}
    return result, check_objects(root / "objects.tar")

def seal(root, commit, original_root, postgres_image, identity_image):
    root = private_root(root)
    if {p.name for p in root.iterdir()} != set(FILES):
        raise ValueError("Unexpected incomplete backup files")
    if not re.fullmatch(r"[a-f0-9]{40}", commit) or not all(
        re.fullmatch(r"sha256:[a-f0-9]{64}", image) for image in (postgres_image, identity_image)
    ):
        raise ValueError("Invalid version identity")
    if not Path(original_root).is_absolute():
        raise ValueError("Invalid original stand path")
    files, storage = inspect(root)
    manifest = {"formatVersion": 1, "commit": commit,
                "originalRoot": original_root,
                "createdUtc": datetime.datetime.now(datetime.timezone.utc).isoformat(),
                "postgresImage": postgres_image, "identityImage": identity_image,
                "files": files, "storage": storage}
    fd = os.open(root / MANIFEST, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as output:
        json.dump(manifest, output, sort_keys=True, indent=2)
        output.write("\n")
        output.flush()
        os.fsync(output.fileno())
    # Flush data and the directory before the caller publishes the bundle.
    for name in FILES:
        with (root / name).open("rb") as stream:
            os.fsync(stream.fileno())
    fd = os.open(root, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)

def verify(root):
    root = private_root(root)
    if {p.name for p in root.iterdir()} != set(FILES) | {MANIFEST}:
        raise ValueError("Unexpected backup files")
    if private_file(root / MANIFEST) > 65536:
        raise ValueError("Oversized backup manifest")
    manifest = json.loads((root / MANIFEST).read_text(encoding="utf-8"))
    if (manifest.get("formatVersion") != 1 or
            not re.fullmatch(r"[a-f0-9]{40}", manifest.get("commit", "")) or
            not Path(manifest.get("originalRoot", "")).is_absolute() or
            not all(re.fullmatch(r"sha256:[a-f0-9]{64}", manifest.get(key, ""))
                    for key in ("postgresImage", "identityImage"))):
        raise ValueError("Unsupported backup manifest")
    created = datetime.datetime.fromisoformat(manifest["createdUtc"])
    if created.utcoffset() != datetime.timedelta(0):
        raise ValueError("Invalid backup creation timestamp")
    files, storage = inspect(root)
    if manifest.get("files") != files or manifest.get("storage") != storage:
        raise ValueError("Backup manifest mismatch")
    return {"ok": True, "commit": manifest["commit"], **storage}

if __name__ == "__main__":
    try:
        if len(sys.argv) == 7 and sys.argv[1] == "seal":
            seal(*sys.argv[2:])
        elif len(sys.argv) == 3 and sys.argv[1] == "verify":
            print(json.dumps(verify(sys.argv[2])))
        else:
            raise ValueError("Expected seal or verify")
    except (OSError, ValueError, TypeError, AttributeError, KeyError, tarfile.TarError):
        raise SystemExit("Backup validation failed; inspect private backup without exposing secrets.")
