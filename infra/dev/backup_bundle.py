"""Seal and verify a private offline playtest backup. Never extract archives."""
import datetime
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shlex
import shutil
import stat
import uuid
import sys
import tarfile

FILES = ("postgres.dump", "identity.tar", "objects.tar", "bootstrap.tar")
MANIFEST = "manifest.json"
CHUNK = 1024 * 1024
MAX_BLOB = 320 * 1024 * 1024
MAX_ENTRIES = 1_000_258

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
            if parts and name.parent not in seen:
                raise ValueError("Missing object archive parent")
            seen.add(name)
            if member.isdir():
                if parts and (len(parts) != 1 or
                              (parts[0] != ".allocation" and not re.fullmatch(r"[a-f0-9]{2}", parts[0]))):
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

def check_tree(path):
    # The backup is trusted local material, but restore never accepts links,
    # devices, escaping paths, ambiguous members or elevated permission bits.
    seen = set()
    with tarfile.open(path, "r|") as archive:
        for member in archive:
            name = PurePosixPath(member.name)
            if (len(seen) >= MAX_ENTRIES or len(member.name) > 4096 or
                    name.is_absolute() or ".." in name.parts or name in seen or
                    not (member.isdir() or member.isfile()) or
                    member.mode & 0o7000 or (not name.parts and not member.isdir())):
                raise ValueError("Unsafe backup tree entry")
            if name.parts and name.parent not in seen:
                raise ValueError("Backup parent directory missing")
            seen.add(name)
    if PurePosixPath(".") not in seen:
        raise ValueError("Missing backup tree root")

def inspect(root):
    result = {name: digest_file(root / name) for name in FILES}
    check_tree(root / "identity.tar")
    check_tree(root / "bootstrap.tar")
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

def verified_manifest(root):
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
    return manifest

def verify(root):
    manifest = verified_manifest(root)
    return {"ok": True, "commit": manifest["commit"], **manifest["storage"]}

def extract_private_tree(path, destination):
    # Only called after verification, and only into a new owner-only tree.
    # Do not let tar restore archive ownership or create special entries.
    destination.mkdir(mode=0o700)
    directories = []
    with tarfile.open(path, "r|") as archive:
        for member in archive:
            name = PurePosixPath(member.name)
            if name.is_absolute() or ".." in name.parts or not (member.isdir() or member.isfile()):
                raise ValueError("Unsafe restore entry")
            target = destination.joinpath(*name.parts)
            mode = member.mode & 0o777
            if mode & 0o022:
                raise ValueError("Writable non-owner restore entry")
            if member.isdir():
                if name.parts:
                    target.mkdir(mode=0o700)
                directories.append((target, mode))
            else:
                with archive.extractfile(member) as source, target.open("xb") as output:
                    shutil.copyfileobj(source, output, CHUNK)
                target.chmod(mode)
    for target, mode in reversed(directories):
        target.chmod(mode)

PATHS = {
    "LOCUS_IDENTITY_TLS_DIR": "identity",
    "LOCUS_DEV_REALM_FILE": "identity/realm.json",
    "LOCUS_DEV_API_CERT": "api/tls.crt",
    "LOCUS_DEV_API_KEY": "api/tls.key",
}
REQUIRED = set(PATHS) | {
    "LOCUS_DEV_DB_PASSWORD", "LOCUS_IDENTITY_ADMIN", "LOCUS_IDENTITY_PASSWORD",
    "LOCUS_DEV_SUBJECT", "LOCUS_DEV_DEMO_REQUEST",
}
OPTIONAL = {"LOCUS_DEV_SECOND_SUBJECT"}

def rebase_bootstrap(bootstrap):
    # Never source archived shell code. Accept only the exact generated
    # export schema and rewrite it as shell-quoted literal values.
    env_path = bootstrap / "env.sh"
    if private_file(env_path) > 65536:
        raise ValueError("Oversized bootstrap config")
    values = {}
    for line in env_path.read_text(encoding="utf-8").splitlines():
        words = shlex.split(line)
        if len(words) != 2 or words[0] != "export" or "=" not in words[1]:
            raise ValueError("Unexpected bootstrap shell syntax")
        key, value = words[1].split("=", 1)
        if key not in REQUIRED | OPTIONAL or key in values or not value:
            raise ValueError("Unexpected bootstrap setting")
        values[key] = value
    if not REQUIRED <= values.keys() or not re.fullmatch(r"[a-fA-F0-9]{32,128}", values["LOCUS_DEV_DB_PASSWORD"]):
        raise ValueError("Incomplete bootstrap")
    for key in ("LOCUS_DEV_SUBJECT", "LOCUS_DEV_DEMO_REQUEST", "LOCUS_DEV_SECOND_SUBJECT"):
        if key in values and str(uuid.UUID(values[key])) != values[key]:
            raise ValueError("Invalid generated UUID")
    for key, relative in PATHS.items():
        target = bootstrap / relative
        if key == "LOCUS_IDENTITY_TLS_DIR":
            if not target.is_dir():
                raise ValueError("Missing identity directory")
        elif not target.is_file():
            raise ValueError("Missing bootstrap material")
        values[key] = str(target)
    if (bootstrap / "generated").read_text(encoding="utf-8") != "1\n":
        raise ValueError("Not a generated private stand")
    temporary = bootstrap / ".env.restore"
    with temporary.open("x", encoding="utf-8") as output:
        temporary.chmod(0o600)
        for key, value in values.items():
            output.write("export " + key + "=" + shlex.quote(value) + "\n")
        output.flush()
        os.fsync(output.fileno())
    temporary.replace(env_path)
    return values["LOCUS_DEV_SUBJECT"]

def restore_files(source, destination, commit):
    source, destination = private_root(source), private_root(destination)
    if (source == destination or source in destination.parents or destination in source.parents or
            any(destination.iterdir())):
        raise ValueError("Restore requires a separate empty root")
    manifest = verified_manifest(source)
    if manifest["commit"] != commit:
        raise ValueError("Restore requires the backup checkout version")
    os.umask(0o077)
    extract_private_tree(source / "objects.tar", destination / "objects")
    extract_private_tree(source / "bootstrap.tar", destination / "bootstrap")
    subject = rebase_bootstrap(destination / "bootstrap")
    return {"subject": subject, "identityImage": manifest["identityImage"]}

if __name__ == "__main__":
    try:
        if len(sys.argv) == 7 and sys.argv[1] == "seal":
            seal(*sys.argv[2:])
        elif len(sys.argv) == 3 and sys.argv[1] == "verify":
            print(json.dumps(verify(sys.argv[2])))
        elif len(sys.argv) == 5 and sys.argv[1] == "restore-files":
            print(json.dumps(restore_files(*sys.argv[2:])))
        else:
            raise ValueError("Expected seal or verify")
    except (OSError, ValueError, TypeError, AttributeError, KeyError, tarfile.TarError):
        raise SystemExit("Backup validation failed; inspect private backup without exposing secrets.")
