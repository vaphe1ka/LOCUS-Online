"""Backend artifact identity, layout and atomic immutable staging."""
import hashlib
import json
import os
from pathlib import Path
import stat
import sys
import tempfile
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "infra/release"))
import backend_candidate as candidate

COMMIT = "a"*40
SCHEMA = 37


def reject(fn):
    try:
        fn()
    except (OSError, ValueError, zipfile.BadZipFile):
        return
    raise AssertionError("Unsafe backend candidate accepted")


with tempfile.TemporaryDirectory() as raw:
    root = Path(raw)
    publish = root / "publish"
    publish.mkdir()
    for name in ("Locus.Server.dll", "Locus.Server.deps.json", "Locus.Server.runtimeconfig.json",
                 "Npgsql.dll", "Locus.Server.pdb"):
        (publish / name).write_bytes(b"fixture")
    metrics = root / "publish_metrics.py"
    metrics.write_bytes(b"print('metrics')")
    output = root / "candidate"
    secret = publish / "appsettings.Production.json"
    secret.write_bytes(b"fixture secret")
    reject(lambda: candidate.pack(publish, metrics, output, COMMIT, SCHEMA))
    assert not output.exists()
    secret.unlink()
    manifest = candidate.pack(publish, metrics, output, COMMIT, SCHEMA)
    m, z = output / candidate.MANIFEST, output / candidate.NAME
    with candidate.verified(m, z, COMMIT, SCHEMA) as (_, archive):
        assert "Locus.Server.pdb" not in archive.namelist()
    reject(lambda: candidate.pack(publish, metrics, output, COMMIT, SCHEMA))
    def verify(commit=COMMIT, schema=SCHEMA):
        with candidate.verified(m, z, commit, schema):
            pass
    reject(lambda: verify(commit="b"*40))
    reject(lambda: verify(schema=SCHEMA+1))
    original = z.read_bytes()
    z.write_bytes(original+b"tamper")
    reject(verify)
    z.write_bytes(original)
    releases = root / "releases"
    releases.mkdir()
    destination = releases / COMMIT
    candidate.stage(m, z, destination, COMMIT, SCHEMA)
    assert (destination / "Locus.Server.dll").read_bytes() == b"fixture"
    assert (destination / "ops/publish_metrics.py").read_bytes() == metrics.read_bytes()
    assert stat.S_IMODE(destination.stat().st_mode) == 0o555
    assert stat.S_IMODE((destination / "Locus.Server.dll").stat().st_mode) == 0o444
    assert json.loads((destination / candidate.MANIFEST).read_text()) == manifest
    reject(lambda: candidate.stage(m, z, destination, COMMIT, SCHEMA))
    for directory, _, _ in os.walk(destination):
        os.chmod(directory, 0o700)

    def malformed(name, mode=stat.S_IFREG|0o444):
        z.write_bytes(original)
        with zipfile.ZipFile(z, "a") as archive:
            entry = zipfile.ZipInfo(name)
            entry.create_system = 3
            entry.external_attr = mode << 16
            archive.writestr(entry, b"unexpected")
        raw = z.read_bytes()
        m.write_text(json.dumps(manifest | {"bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest(),
                                           "entries": manifest["entries"]+1,
                                           "expandedBytes": manifest["expandedBytes"]+10}))
        reject(verify)
    malformed("../escape.dll")
    malformed("npgsql.dll")
    malformed("extra.dll", stat.S_IFLNK|0o777)
    malformed("appsettings.json")
print("Backend candidate identity, archive integrity and immutable no-overwrite staging passed.")
