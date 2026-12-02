#!/usr/bin/env python3
"""Create, verify and stage a framework-dependent Linux backend candidate."""
import argparse
import contextlib
import ctypes
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import tempfile
import zipfile

def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate manifest key")
        result[key] = value
    return result

NAME = "LOCUS-backend-linux-x64.zip"
MANIFEST = "LOCUS-backend-linux-x64.manifest.json"
FRAMEWORK = "net10.0"
MAX_ZIP = 128 * 1024**2
MAX_EXPANDED = 256 * 1024**2
MAX_ENTRIES = 4096
REQUIRED = {"Locus.Server.dll", "Locus.Server.deps.json",
            "Locus.Server.runtimeconfig.json", "ops/publish_metrics.py"}
FIELDS = {"formatVersion", "platform", "targetFramework", "schemaVersion",
          "commit", "file", "bytes", "sha256", "entries", "expandedBytes"}
SAFE = re.compile(r"[A-Za-z0-9._-]{1,255}\Z")


def require_identity(commit, schema):
    if not isinstance(commit, str) or not re.fullmatch(r"[a-f0-9]{40}", commit):
        raise ValueError("Expected full lowercase Git commit")
    if type(schema) is not int or not 1 <= schema <= 100000:
        raise ValueError("Invalid expected schema version")


def allowed(name):
    parts = name.split("/")
    if len(name) > 1024 or any(p in (".", "..") or not SAFE.fullmatch(p) for p in parts):
        return False
    if name == "ops/publish_metrics.py":
        return True
    # Framework-dependent deployment only; no arbitrary config, source,
    # credentials, symbols or executables from the build environment.
    return (name.endswith((".dll", ".so")) or
            name in ("Locus.Server.deps.json", "Locus.Server.runtimeconfig.json",
                     "Locus.Server.staticwebassets.endpoints.json"))


def layout(archive):
    entries = archive.infolist()
    if not 1 <= len(entries) <= MAX_ENTRIES:
        raise ValueError("Backend archive entry budget exceeded")
    names = set()
    nodes = {}
    total = 0
    for entry in entries:
        name = entry.orig_filename
        if not allowed(name) or entry.filename != name or entry.is_dir():
            raise ValueError("Unexpected backend archive path")
        if stat.S_IFMT(entry.external_attr >> 16) != stat.S_IFREG:
            raise ValueError("Backend archive must contain only regular files")
        if entry.flag_bits & 1 or entry.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED):
            raise ValueError("Unsupported archive encoding")
        if name in names or entry.file_size <= 0:
            raise ValueError("Duplicate or empty backend member")
        names.add(name)
        parts = name.split("/")
        for i in range(1, len(parts)+1):
            prefix = "/".join(parts[:i])
            value = (prefix, "file" if i == len(parts) else "directory")
            if nodes.setdefault(prefix.casefold(), value) != value:
                raise ValueError("Conflicting backend archive paths")
        total += entry.file_size
        if total > MAX_EXPANDED:
            raise ValueError("Backend expanded size budget exceeded")
    if not REQUIRED <= names:
        raise ValueError("Required backend runtime files missing")
    return len(entries), total


def digest(stream, limit):
    sha = hashlib.sha256()
    total = 0
    while chunk := stream.read(1024 * 1024):
        total += len(chunk)
        if total > limit:
            raise ValueError("Backend archive byte budget exceeded")
        sha.update(chunk)
    return total, sha.hexdigest()


@contextlib.contextmanager
def verified(manifest_path, archive_path, commit, schema):
    require_identity(commit, schema)
    with manifest_path.open("rb") as stream:
        raw = stream.read(65537)
    if len(raw) > 65536:
        raise ValueError("Manifest budget exceeded")
    manifest = json.loads(raw, object_pairs_hook=unique_object)
    if (not isinstance(manifest, dict) or set(manifest) != FIELDS or
            type(manifest["formatVersion"]) is not int or manifest["formatVersion"] != 1 or
            manifest["platform"] != "linux-x64" or manifest["targetFramework"] != FRAMEWORK or
            manifest["commit"] != commit or type(manifest["schemaVersion"]) is not int or
            manifest["schemaVersion"] != schema or manifest["file"] != NAME or archive_path.name != NAME or
            type(manifest["bytes"]) is not int or not 1 <= manifest["bytes"] <= MAX_ZIP or
            not isinstance(manifest["sha256"], str) or not re.fullmatch(r"[a-f0-9]{64}", manifest["sha256"])):
        raise ValueError("Unexpected backend candidate identity")
    # Hash and inspect the same opened descriptor. The operator must keep
    # the candidate directory private and immutable throughout this process.
    with archive_path.open("rb") as source:
        count, sha = digest(source, manifest["bytes"])
        if (count, sha) != (manifest["bytes"], manifest["sha256"]):
            raise ValueError("Backend archive digest or length mismatch")
        with zipfile.ZipFile(source) as archive:
            entries, expanded = layout(archive)
            if (type(manifest["entries"]) is not int or manifest["entries"] != entries or
                    type(manifest["expandedBytes"]) is not int or manifest["expandedBytes"] != expanded):
                raise ValueError("Backend archive inventory mismatch")
            yield manifest, archive


def pack(publish, metrics, output, commit, schema):
    require_identity(commit, schema)
    if not publish.is_dir() or publish.is_symlink() or output.exists() or output.is_symlink():
        raise ValueError("Expected existing publish tree and new output directory")
    sources = {}
    for path in publish.rglob("*"):
        relative = path.relative_to(publish).as_posix()
        info = path.lstat()
        if stat.S_ISDIR(info.st_mode):
            continue
        if not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
            raise ValueError("Unexpected publish tree member")
        if path.suffix in (".pdb", ".xml") or relative == "web.config":
            continue
        if not allowed(relative) or relative == "ops/publish_metrics.py":
            raise ValueError("Unexpected file in backend publish tree")
        sources[relative] = path
    if not metrics.is_file() or metrics.is_symlink():
        raise ValueError("Missing monitoring helper")
    sources["ops/publish_metrics.py"] = metrics
    if not REQUIRED <= sources.keys() or len(sources) > MAX_ENTRIES:
        raise ValueError("Incomplete backend publish tree")
    output.mkdir(mode=0o700)
    try:
        archive_path = output / NAME
        total = 0
        with zipfile.ZipFile(archive_path, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
            for name, path in sorted(sources.items()):
                size = path.stat().st_size
                total += size
                if size <= 0 or total > MAX_EXPANDED:
                    raise ValueError("Backend package size outside budget")
                entry = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
                entry.create_system = 3
                entry.external_attr = (stat.S_IFREG | 0o444) << 16
                entry.compress_type = zipfile.ZIP_DEFLATED
                with path.open("rb") as source, archive.open(entry, "w") as target:
                    shutil.copyfileobj(source, target, 1024 * 1024)
        with archive_path.open("rb") as stream:
            count, sha = digest(stream, MAX_ZIP)
        manifest = {"formatVersion": 1, "platform": "linux-x64", "targetFramework": FRAMEWORK,
                    "schemaVersion": schema, "commit": commit, "file": NAME, "bytes": count,
                    "sha256": sha, "entries": len(sources), "expandedBytes": total}
        with (output / MANIFEST).open("x", encoding="utf-8") as stream:
            json.dump(manifest, stream, sort_keys=True, indent=2)
            stream.write("\n")
        with verified(output / MANIFEST, archive_path, commit, schema):
            pass
        return manifest
    except BaseException:
        shutil.rmtree(output)
        raise


def fsync_dir(path):
    fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def publish_directory(source, destination):
    # Linux renameat2 with RENAME_NOREPLACE: never replace an installed
    # directory, even if a concurrent trusted operator stages the same ID.
    libc = ctypes.CDLL(None, use_errno=True)
    rename = libc.renameat2
    rename.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint]
    rename.restype = ctypes.c_int
    if rename(-100, os.fsencode(source), -100, os.fsencode(destination), 1):
        error = ctypes.get_errno()
        raise OSError(error, os.strerror(error))


def stage(manifest_path, archive_path, destination, commit, schema):
    require_identity(commit, schema)
    parent = destination.parent
    if (not destination.is_absolute() or destination.name != commit or
            parent.resolve() != parent or destination.exists() or destination.is_symlink()):
        raise ValueError("Expected new absolute commit-named release directory")
    info = parent.stat()
    if info.st_uid != os.geteuid() or not stat.S_ISDIR(info.st_mode) or info.st_mode & 0o022:
        raise ValueError("Release parent must be controlled by the installing owner")
    with verified(manifest_path, archive_path, commit, schema) as (manifest, archive):
        temporary = Path(tempfile.mkdtemp(prefix=".locus-stage-", dir=parent))
        try:
            for entry in archive.infolist():
                target = temporary / entry.filename
                target.parent.mkdir(parents=True, exist_ok=True)
                total = 0
                with archive.open(entry) as source, target.open("xb") as output:
                    while chunk := source.read(1024 * 1024):
                        total += len(chunk)
                        if total > entry.file_size:
                            raise ValueError("Archive member exceeds declared size")
                        output.write(chunk)
                    if total != entry.file_size:
                        raise ValueError("Archive member length mismatch")
                    output.flush()
                    os.fchmod(output.fileno(), 0o444)
                    os.fsync(output.fileno())
            # Keep the verified release identity alongside the immutable
            # install. There is no automatic activation or service restart.
            with (temporary / MANIFEST).open("x", encoding="utf-8") as output:
                json.dump(manifest, output, sort_keys=True, indent=2)
                output.write("\n")
                output.flush()
                os.fchmod(output.fileno(), 0o444)
                os.fsync(output.fileno())
            for directory, _, _ in os.walk(temporary, topdown=False):
                os.chmod(directory, 0o555)
                fsync_dir(directory)
            publish_directory(temporary, destination)
            fsync_dir(parent)
            return manifest
        finally:
            if temporary.exists():
                for directory, _, _ in os.walk(temporary):
                    os.chmod(directory, 0o700)
                shutil.rmtree(temporary)


def build_info(publish, commit):
    result = subprocess.run(["dotnet", str((publish / "Locus.Server.dll").resolve()), "build-info"],
                            check=True, capture_output=True, timeout=30)
    info = json.loads(result.stdout, object_pairs_hook=unique_object)
    if (info["targetFramework"] != FRAMEWORK or
            not info["informationalVersion"].endswith("+" + commit)):
        raise ValueError("Published assembly does not identify the expected commit")
    return info["schemaVersion"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="action", required=True)
    create = commands.add_parser("create")
    create.add_argument("publish", type=Path)
    create.add_argument("output", type=Path)
    create.add_argument("--commit", required=True)
    for action in ("verify", "stage"):
        sub = commands.add_parser(action)
        sub.add_argument("manifest", type=Path)
        sub.add_argument("archive", type=Path)
        sub.add_argument("--commit", required=True)
        sub.add_argument("--schema", required=True, type=int)
        if action == "stage":
            sub.add_argument("--destination", required=True, type=Path)
    args = parser.parse_args()
    try:
        if args.action == "create":
            if not re.fullmatch(r"[a-f0-9]{40}", args.commit):
                raise ValueError("Invalid build commit")
            schema = build_info(args.publish, args.commit)
            result = pack(args.publish, Path(__file__).with_name("publish_metrics.py"),
                          args.output, args.commit, schema)
        elif args.action == "stage":
            result = stage(args.manifest, args.archive, args.destination, args.commit, args.schema)
        else:
            with verified(args.manifest, args.archive, args.commit, args.schema) as (result, _):
                pass
        print(json.dumps(result, sort_keys=True))
    except (OSError, ValueError, TypeError, KeyError, AttributeError, zipfile.BadZipFile, subprocess.SubprocessError):
        parser.exit(1, "Backend candidate rejected; inspect trusted build identity and private paths.\n")


if __name__ == "__main__":
    main()
