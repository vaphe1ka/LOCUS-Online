"""Real disposable ext4 volume: validate quota and actual exhaustion."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys

dll, root, ordinary = map(lambda value: Path(value).resolve(),sys.argv[1:4])
reserve=64*1024*1024
env=dict(os.environ,LOCUS_OBJECT_ROOT=str(root),LOCUS_OBJECT_VOLUME_MAX_BYTES=str(512*1024*1024),
         LOCUS_OBJECT_RESERVE_BYTES=str(reserve))

def call(*args, expected=0, settings=env):
    result=subprocess.run(["dotnet",str(dll),*map(str,args)],env=settings,
                          capture_output=True,text=True,timeout=45)
    assert result.returncode==expected,(args,result.stdout,result.stderr)
    return json.loads(result.stdout) if expected==0 else None

snapshot=call("object","inventory")
assert 384*1024*1024<=snapshot["capacityBytes"]<=512*1024*1024
call("object","inventory",expected=1,settings=dict(env,LOCUS_OBJECT_ROOT=str(ordinary)))
call("object","inventory",expected=1,settings=dict(env,LOCUS_OBJECT_VOLUME_MAX_BYTES=str(384*1024*1024)))
call("object","inventory",expected=1,settings=dict(env,LOCUS_OBJECT_VOLUME_MAX_BYTES="invalid"))

source=ordinary/"volume-source"
source.write_bytes(b"existing blob")
digest=hashlib.sha256(source.read_bytes()).hexdigest()
call("object","put",source,digest,source.stat().st_size)
new=ordinary/"volume-new"
new.write_bytes(b"new blob under full disk")
new_digest=hashlib.sha256(new.read_bytes()).hexdigest()
free=call("object","inventory")["freeBytes"]
filler=root/".test-fill"
try:
    # Allocate physical extents, not a sparse file or a fake capacity.
    subprocess.run(["fallocate","-l",str(free-reserve+1024*1024),str(filler)],
                   check=True,timeout=30)
    call("object","put",new,new_digest,new.stat().st_size,expected=1)
    call("object","put",source,digest,source.stat().st_size)
    assert not (root/new_digest[:2]/new_digest).exists()
    assert not list(root.glob("*/.pending-*"))
finally:
    filler.unlink(missing_ok=True)
call("object","put",new,new_digest,new.stat().st_size)
assert call("object","verify",new_digest,new.stat().st_size)["sha256"]==new_digest
# Bind aliases break the dedicated ownership contract, even if they point
# at the same filesystem root. CI only: operator can mount/unmount.
alias=ordinary/"alias"
alias.mkdir()
try:
    subprocess.run(["sudo","mount","--bind",str(root),str(alias)],check=True,timeout=15)
    try:
        call("object","inventory",expected=1)
    finally:
        subprocess.run(["sudo","umount",str(alias)],check=True,timeout=15)
finally:
    alias.rmdir()
assert call("object","inventory")["capacityBytes"]==snapshot["capacityBytes"]
print("Dedicated ext4 physical quota, exhaustion, dedup and alias rejection passed.")
