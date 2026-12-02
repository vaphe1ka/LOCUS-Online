#!/usr/bin/env python3
"""Publish one private queue metrics snapshot atomically for a textfile collector."""
import argparse
import math
import os
import re
import resource
from pathlib import Path
import stat
import subprocess
import tempfile

MAX_BYTES=64*1024
SAMPLE=re.compile(rb'locus_[a-z0-9_]+(?:\{[a-z]+="[A-Za-z]+"(?:,[a-z]+="[A-Za-z]+")*\})? [+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?')
TYPE=re.compile(rb'# TYPE locus_[a-z0-9_]+ gauge')

def bound_output():
    # Applies only to the trusted child on this Linux operator host.
    resource.setrlimit(resource.RLIMIT_FSIZE,(MAX_BYTES+1,MAX_BYTES+1))

# The producer has a fixed schema. Validate required snapshot fields and
# reject non-text/truncated/foreign output before replacing an older sample.
def validate(raw):
    if not raw or len(raw)>MAX_BYTES or not raw.endswith(b"\n"):
        raise ValueError("Invalid metrics byte length")
    if any(c not in (10,13) and not 32<=c<=126 for c in raw):
        raise ValueError("Invalid metrics text")
    lines=raw.splitlines()
    if len(lines)>128:
        raise ValueError("Metrics line budget exceeded")
    prefixes=(b"locus_operational_snapshot_timestamp_seconds ",
              b"locus_operational_ok ",b"locus_object_free_bytes ")
    for prefix in prefixes:
        matches=[line[len(prefix):] for line in lines if line.startswith(prefix)]
        if len(matches)!=1:
            raise ValueError("Missing or repeated metrics sample")
        try:
            number=float(matches[0])
        except ValueError:
            raise ValueError("Invalid metrics sample") from None
        if not math.isfinite(number) or number<0:
            raise ValueError("Invalid metrics value")
        if prefix==prefixes[1] and number not in (0,1):
            raise ValueError("Invalid operational status")
    if not all(TYPE.fullmatch(line) or SAMPLE.fullmatch(line) for line in lines):
        raise ValueError("Unexpected metrics output")


def publish(destination, command):
    destination=Path(destination)
    if destination.name!="locus.prom" or not destination.is_absolute():
        raise ValueError("Expected an absolute locus.prom destination")
    parent=destination.parent
    if parent.resolve()!=parent:
        raise ValueError("Noncanonical metrics directory")
    info=parent.stat()
    if not stat.S_ISDIR(info.st_mode) or info.st_uid!=os.geteuid() or info.st_mode&0o022:
        raise ValueError("Metrics directory must be owner controlled")
    # Use a private tempfile rather than an unbounded in-memory pipe.
    # The producer is trusted, but a broken producer must not publish
    # excessive output or retain its partial temporary result.
    fd,name=tempfile.mkstemp(prefix=".locus-metrics-",dir=parent)
    try:
        with os.fdopen(fd,"w+b") as output:
            result=subprocess.run(command,stdout=output,stderr=subprocess.DEVNULL,
                                  timeout=25,check=False,preexec_fn=bound_output)
            if result.returncode:
                raise RuntimeError("Metrics command failed")
            output.seek(0)
            validate(output.read(MAX_BYTES+1))
            output.flush()
            os.fchmod(output.fileno(),0o640)
            os.fsync(output.fileno())
        os.replace(name,destination)
        directory=os.open(parent,os.O_RDONLY|os.O_DIRECTORY|os.O_NOFOLLOW)
        try:
            os.fsync(directory)
        finally:
            os.close(directory)
    finally:
        try:
            os.unlink(name)
        except FileNotFoundError:
            pass


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination",type=Path)
    parser.add_argument("dll",type=Path)
    args=parser.parse_args()
    if not args.dll.is_absolute():
        parser.error("Expected an absolute backend DLL path")
    try:
        publish(args.destination,["dotnet",str(args.dll),"queues","metrics"])
    except (OSError,ValueError,RuntimeError,subprocess.TimeoutExpired):
        parser.exit(1,"Metrics snapshot not published; inspect local queue probe.\n")


if __name__=="__main__":
    main()
