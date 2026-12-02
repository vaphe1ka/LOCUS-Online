"""Exercise durable object commit, concurrent dedup, corrupt-object rejection,
and complete package storage using real workers and a bounded stage."""
import concurrent.futures
import hashlib
import fcntl
import time
import json
import os
from pathlib import Path
import stat
import subprocess
import sys

dll, root = map(lambda s: Path(s).resolve(), sys.argv[1:3])
store = root / "objects"
store.mkdir(mode=0o700)
env = dict(os.environ, LOCUS_OBJECT_ROOT=str(store))

def call(*args, expected=0, custom_env=None, timeout=75):
    proc = subprocess.run(["dotnet", str(dll), *map(str, args)], capture_output=True,
                          text=True, timeout=timeout, env=custom_env or env)
    assert proc.returncode == expected, (args, proc.returncode, proc.stdout, proc.stderr)
    if expected == 1:
        assert not proc.stdout
        return
    return json.loads(proc.stdout)

def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest(), path.stat().st_size
def object_path(h):
    return store / h[:2] / h

source = root / "raw-blob"
source.write_bytes(os.urandom(1024*1024))
h, size = digest(source)
expected = {"key": "sha256/" + h, "sha256": h, "bytes": size}
# All contenders must succeed and converge to exactly one immutable file.
with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
    results = list(pool.map(lambda _: call("object", "put", source, h, size), range(12)))
assert all(r == expected for r in results)
target = object_path(h)
assert target.read_bytes() == source.read_bytes()
assert stat.S_IMODE(target.stat().st_mode) == 0o400
inode = target.stat().st_ino
assert call("object", "verify", h, size) == expected
assert call("object", "put", source, h, size) == expected
assert target.stat().st_ino == inode
# An existing digest needs no additional allocation, but the body must
# still match. An impossibly high reserve rejects a new object before IO.
capacity = call("object", "inventory")["capacityBytes"]
full = dict(env, LOCUS_OBJECT_RESERVE_BYTES=str(capacity + 1))
assert call("object", "put", source, h, size, custom_env=full) == expected
different = root / "capacity-blob"
different.write_bytes(os.urandom(4096))
other_hash, other_size = digest(different)
call("object", "put", different, other_hash, other_size, expected=1, custom_env=full)
call("object", "put", different, h, size, expected=1, custom_env=full)
assert not object_path(other_hash).exists()
assert not list(store.glob("*/.pending-*"))
call("object", "inventory", expected=1, custom_env=dict(env, LOCUS_OBJECT_RESERVE_BYTES="0"))
gate = store / ".allocation"
assert gate.is_dir() and not list(gate.iterdir())
# Every process must wait for the same allocation gate, independently
# of shard. Existing-object verification may proceed while it is held.
fd = os.open(gate, os.O_RDONLY | os.O_DIRECTORY)
try:
    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    with subprocess.Popen(["dotnet", str(dll), "object", "put", str(different),
                           other_hash, str(other_size)], env=env,
                          stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True) as pending:
        time.sleep(0.5)
        assert pending.poll() is None
        assert not object_path(other_hash).exists()
        assert call("object", "put", source, h, size) == expected
        fcntl.flock(fd, fcntl.LOCK_UN)
        stdout, stderr = pending.communicate(timeout=75)
        assert pending.returncode == 0, stderr
        assert json.loads(stdout)["sha256"] == other_hash
finally:
    os.close(fd)
assert object_path(other_hash).read_bytes() == different.read_bytes()
call("object", "put", source, "0"*64, size, expected=1)
call("object", "put", source, h, size-1, expected=1)
call("object", "verify", "../x", size, expected=1)
assert not object_path("0"*64).exists()

# An operator-level corruption is detected but not repaired by put.
target.chmod(0o600)
target.write_bytes(b"x"*size)
target.chmod(0o400)
call("object", "verify", h, size, expected=1)
call("object", "put", source, h, size, expected=1)
assert target.stat().st_ino == inode and target.read_bytes() == b"x"*size
# Symlinked root and permissive root fail closed.
alias = root / "object-alias"
alias.symlink_to(store, target_is_directory=True)
call("object", "verify", h, size, expected=1, custom_env=dict(env, LOCUS_OBJECT_ROOT=str(alias)))
loose = root / "loose-objects"
loose.mkdir(mode=0o755)
call("object", "put", source, h, size, expected=1, custom_env=dict(env, LOCUS_OBJECT_ROOT=str(loose)))

stage = root / "stage"
def clear_stage():
    for file in stage.iterdir():
        file.unlink()
clear_stage()
good = root / "prepared.locuspack"
receipt = call("worker", "store", good, stage, timeout=390)
assert receipt["ok"] and receipt["kind"] == "storedPackage"
assert receipt["archive"]["sha256"] == digest(good)[0]
for ref in [receipt["archive"],receipt["thumbnail"]] + [f["blob"] for f in receipt["files"]]:
    assert call("object", "verify", ref["sha256"], ref["bytes"]) == ref
    assert digest(object_path(ref["sha256"])) == (ref["sha256"], ref["bytes"])
count = len(list(store.glob("*/*")))
clear_stage()
again = call("worker", "store", good, stage, timeout=390)
assert again == receipt and len(list(store.glob("*/*"))) == count
clear_stage()
bad = call("worker", "store", root / "invalid-timing.locuspack", stage, expected=2, timeout=390)
assert not bad["ok"] and len(list(store.glob("*/*"))) == count
assert not list(store.glob("*/.pending-*"))

# Inventory and bounded pending-only cleanup. Historical/unknown committed
# content is never removed by this command, even when unreferenced.
shard = target.parent
old = shard / (".pending-" + "a"*32)
empty = shard / (".pending-" + "b"*32)
fresh = shard / (".pending-" + "c"*32)
old.write_bytes(b"interrupted")
empty.touch()
fresh.write_bytes(b"still recent")
for path in (old, empty):
    os.utime(path, (time.time()-7200, time.time()-7200))
snapshot = call("object", "inventory")
assert not snapshot["busy"] and snapshot["pending"] == 3
assert snapshot["reclaimablePending"] == 2 and snapshot["removed"] == 0
assert snapshot["reclaimablePendingBytes"] == old.stat().st_size
fd = os.open(store, os.O_RDONLY | os.O_DIRECTORY)
try:
    fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
    assert call("object", "reap-pending", "--apply")["busy"]
    assert old.exists()
finally:
    os.close(fd)
# Validate all entries before mutating; a symlink is never traversed.
unexpected = shard / (".pending-" + "d"*32)
unexpected.symlink_to(old)
call("object", "reap-pending", "--apply", expected=1)
assert old.exists() and empty.exists() and unexpected.is_symlink()
unexpected.unlink()
removed = call("object", "reap-pending", "--apply")
assert removed["removed"] == 2 and removed["removedBytes"] == len(b"interrupted")
assert not old.exists() and not empty.exists() and fresh.exists()
assert target.stat().st_ino == inode
fresh.unlink()

# Scrub checks the actual digest, not only the mode and size. It permits
# ordinary shared writers and never mutates the corrupted committed object.
fd = os.open(store, os.O_RDONLY | os.O_DIRECTORY)
try:
    fcntl.flock(fd, fcntl.LOCK_SH | fcntl.LOCK_NB)
    scrub = call("object", "scrub", h[:2])
    assert not scrub["busy"] and h in scrub["failed"]
    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
    assert call("object", "scrub", h[:2])["busy"]
finally:
    os.close(fd)
assert target.stat().st_ino == inode and target.read_bytes() == b"x"*size
call("object", "scrub", "../", expected=1)
call("object", "scrub", h[:2], "z"*64, expected=1)

# Generate a small deterministic page fixture in a previously unused shard.
prefix = next(f"{i:02x}" for i in range(256) if not (store / f"{i:02x}").exists())
page_shard = store / prefix
assert call("object", "scrub", prefix)["checked"] == 0
page_shard.mkdir(mode=0o700)
names = []
i = 0
while len(names) < 66:
    data = f"scrub-fixture-{i}".encode()
    i += 1
    key = hashlib.sha256(data).hexdigest()
    if not key.startswith(prefix):
        continue
    path = page_shard / key
    path.write_bytes(data)
    path.chmod(0o400)
    names.append(key)
names.sort()
first = call("object", "scrub", prefix)
assert first["checked"] == 64 and first["next"] == names[63] and not first["failed"]
second = call("object", "scrub", prefix, first["next"])
assert second["checked"] == 2 and second["next"] is None and not second["failed"]
assert first["checkedBytes"] + second["checkedBytes"] == sum(p.stat().st_size for p in page_shard.iterdir())
for p in page_shard.iterdir():
    p.unlink()
page_shard.rmdir()

print("Durable content-addressed storage passed.")
