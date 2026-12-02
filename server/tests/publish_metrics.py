"""Atomic monitoring export retains the old sample on producer failure."""
import importlib.util
import os
from pathlib import Path
import sys
import tempfile

repo=Path(__file__).resolve().parents[2]
spec=importlib.util.spec_from_file_location("metrics_publisher",repo/"infra/release/publish_metrics.py")
module=importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)
good=(b"# TYPE locus_operational_ok gauge\n"
      b"locus_operational_ok 0\n"
      b"locus_operational_snapshot_timestamp_seconds 1700000000\n"
      b"locus_object_free_bytes 4096\n")
with tempfile.TemporaryDirectory() as raw:
    root=Path(raw)
    path=root/"locus.prom"
    def command(payload,code=0):
        return [sys.executable,"-c",f"import sys;sys.stdout.buffer.write({payload!r});sys.exit({code})"]
    module.publish(path,command(good))
    assert path.read_bytes()==good and path.stat().st_mode&0o777==0o640
    old=path.stat().st_ino
    for payload,code in ((good,1),(good[:-1],0),(good+b"junk\n",0),
                         (good.replace(b" 4096",b" NaN"),0),
                         (good+b"locus_operational_ok 1\n",0),
                         (good+b"locus_extra invalid\n",0),
                         (b"x"*65537,0)):
        try:
            module.publish(path,command(payload,code))
        except (ValueError,RuntimeError):
            pass
        else:
            raise AssertionError("Invalid snapshot accepted")
        assert path.stat().st_ino==old and path.read_bytes()==good
        assert list(root.iterdir())==[path]
    module.publish(path,command(good.replace(b" 4096",b" 8192")))
    assert path.stat().st_ino!=old and b"8192" in path.read_bytes()
    root.chmod(0o777)
    try:
        module.publish(path,command(good))
    except ValueError:
        pass
    else:
        raise AssertionError("Writable collector directory accepted")
print("Atomic metrics publication and failure retention passed.")
