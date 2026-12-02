#!/usr/bin/env python3
"""Offline separated-deployment backup. Never start, stop or expose services.

Run as the storage owner with trusted PostgreSQL owner/backup credentials in
libpq environment or service/pass files. Identity snapshot is supplied by the
operator after all writers (including identity) have stopped.
"""
import argparse
import contextlib
import datetime
import fcntl
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile

sys.path.insert(0,str(Path(__file__).resolve().parents[1]/"dev"))
import backup_bundle as common

FILES=("postgres.dump","identity.tar","objects.tar")
MARKER=".restore-incomplete"
MAX_ENTRIES=common.MAX_ENTRIES
HEX=re.compile(r"[a-f0-9]{64}\Z")
SHARD=re.compile(r"[a-f0-9]{2}\Z")
PENDING=re.compile(r"\.pending-[a-f0-9]{32}\Z")
QUARANTINE=re.compile(r"\.quarantine-([a-f0-9]{64})-([0-9]{19})\Z")


def separate(a,b):
    if a==b or a in b.parents or b in a.parents:
        raise ValueError("Backup and storage paths overlap")


def sync_dir(path):
    fd=os.open(path,os.O_RDONLY|os.O_DIRECTORY|os.O_NOFOLLOW)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


@contextlib.contextmanager
def locked_root(path):
    path=Path(path)
    if not path.is_absolute() or path.resolve()!=path:
        raise ValueError("Expected canonical object mount path")
    group=int(os.environ["LOCUS_OBJECT_SHARED_GID"])
    fd=os.open(path,os.O_RDONLY|os.O_DIRECTORY|os.O_NOFOLLOW)
    try:
        info=os.fstat(fd)
        if os.geteuid()==0 or group<=0 or info.st_uid!=os.geteuid() or info.st_gid!=group or stat.S_IMODE(info.st_mode)!=0o750:
            raise ValueError("Expected storage-owned separated 0750 root")
        fcntl.flock(fd,fcntl.LOCK_EX|fcntl.LOCK_NB)
        yield path
    finally:
        os.close(fd)


def add_directory(archive,name):
    info=tarfile.TarInfo(name)
    info.type=tarfile.DIRTYPE
    info.mode=0o700
    archive.addfile(info)


def archive_objects(root,destination):
    # No symlink following or arbitrary tar path generation. Normalize the
    # shared root mode only in the archive; live shards remain private.
    count=1
    with tarfile.open(destination,"w",format=tarfile.PAX_FORMAT) as archive:
        add_directory(archive,".")
        for shard in sorted(root.iterdir()):
            info=shard.lstat()
            if (not stat.S_ISDIR(info.st_mode) or info.st_uid!=os.geteuid()
                    or stat.S_IMODE(info.st_mode)!=0o700
                    or (shard.name!=".allocation" and not SHARD.fullmatch(shard.name))):
                raise ValueError("Unexpected object root entry")
            count+=1
            add_directory(archive,shard.name)
            for path in shard.iterdir():
                count+=1
                info=path.lstat()
                if count>MAX_ENTRIES or shard.name==".allocation" or not stat.S_ISREG(info.st_mode) or info.st_nlink!=1 or info.st_uid!=os.geteuid():
                    raise ValueError("Unexpected object entry")
                if PENDING.fullmatch(path.name):
                    if info.st_size>common.MAX_BLOB or stat.S_IMODE(info.st_mode) not in (0o600,0o400):
                        raise ValueError("Invalid interrupted object write")
                    continue
                q=QUARANTINE.fullmatch(path.name)
                key=q[1] if q else path.name
                if (not HEX.fullmatch(key) or not key.startswith(shard.name)
                        or stat.S_IMODE(info.st_mode)!=0o400 or not 0<info.st_size<=common.MAX_BLOB):
                    raise ValueError("Invalid immutable object")
                entry=tarfile.TarInfo(shard.name+"/"+path.name)
                entry.mode=0o400
                entry.size=info.st_size
                fd=os.open(path,os.O_RDONLY|os.O_NOFOLLOW)
                with os.fdopen(fd,"rb") as source:
                    opened=os.fstat(source.fileno())
                    if (opened.st_dev,opened.st_ino,opened.st_size)!=(info.st_dev,info.st_ino,info.st_size):
                        raise ValueError("Object changed during backup")
                    archive.addfile(entry,source)
    destination.chmod(0o600)
    return common.check_objects(destination)


def command(*args,stdout=subprocess.PIPE):
    # No secrets in argv or output. The operator's libpq environment selects
    # the same game database for psql and pg_dump.
    result=subprocess.run(args,stdout=stdout,stderr=subprocess.DEVNULL,
                          check=True,timeout=3600)
    return result.stdout


def require_client_major(version,tools=("pg_dump","pg_restore")):
    # Custom dump archives are versioned. Do not start a large snapshot
    # using a host's default client from an older PostgreSQL major.
    expected=version//10000
    for tool in tools:
        output=command(tool,"--version").decode("ascii",errors="strict")
        match=re.fullmatch(r"pg_(?:dump|restore) \(PostgreSQL\) ([0-9]+)(?:\.[0-9]+)*(?: [^\r\n]*)?\n?",output)
        if not match or int(match[1])!=expected:
            raise ValueError("PostgreSQL client major does not match the backup server")


def no_other_clients():
    # backend_type may be hidden for other roles. Count all visible PIDs
    # in this database; a concurrent maintenance backend also blocks capture.
    value=command("psql","-X","-qAt","-w","-v","ON_ERROR_STOP=1","-c",
        "SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() "
        "AND pid<>pg_backend_pid()")
    if value.strip()!=b"0":
        raise ValueError("Other game database clients are connected")


def identity_version(value):
    if not isinstance(value,str) or not re.fullmatch(r"[A-Za-z0-9._:@/-]{1,256}",value):
        raise ValueError("Invalid provider version identity")
    return value


def inspect(root):
    files={name:common.digest_file(root/name) for name in FILES}
    common.check_tree(root/"identity.tar")
    return files,common.check_objects(root/"objects.tar")


def seal(root,commit,provider,postgres_version):
    if not re.fullmatch(r"[a-f0-9]{40}",commit):
        raise ValueError("Expected full lowercase Git commit")
    provider=identity_version(provider)
    if type(postgres_version) is not int or not 150000<=postgres_version<1000000:
        raise ValueError("Invalid PostgreSQL server version")
    if {p.name for p in root.iterdir()}!=set(FILES):
        raise ValueError("Unexpected backup files")
    files,storage=inspect(root)
    manifest={"formatVersion":1,"kind":"locus-separated-offline","commit":commit,
              "identityVersion":provider,"postgresVersionNum":postgres_version,"createdUtc":datetime.datetime.now(datetime.timezone.utc).isoformat(),
              "files":files,"storage":storage}
    with (root/common.MANIFEST).open("x",encoding="utf-8") as out:
        json.dump(manifest,out,sort_keys=True,indent=2)
        out.write("\n")
        out.flush()
        os.fchmod(out.fileno(),0o600)
        os.fsync(out.fileno())
    for name in FILES:
        with (root/name).open("rb") as source:
            os.fsync(source.fileno())
    sync_dir(root)
    return manifest


def unique(pairs):
    result={}
    for key,value in pairs:
        if key in result:
            raise ValueError("Duplicate manifest property")
        result[key]=value
    return result


def verify(root):
    root=common.private_root(root)
    if {p.name for p in root.iterdir()}!=set(FILES)|{common.MANIFEST}:
        raise ValueError("Unexpected backup files")
    manifest_path=root/common.MANIFEST
    if common.private_file(manifest_path)>65536:
        raise ValueError("Oversized backup manifest")
    m=json.loads(manifest_path.read_text(encoding="utf-8"),object_pairs_hook=unique)
    if (set(m)!={"formatVersion","kind","commit","identityVersion","postgresVersionNum","createdUtc","files","storage"}
            or type(m["formatVersion"]) is not int or m["formatVersion"]!=1
            or m["kind"]!="locus-separated-offline"
            or not re.fullmatch(r"[a-f0-9]{40}",m["commit"])
            or type(m["postgresVersionNum"]) is not int
            or not 150000<=m["postgresVersionNum"]<1000000
            or datetime.datetime.fromisoformat(m["createdUtc"]).utcoffset()!=datetime.timedelta(0)):
        raise ValueError("Invalid separated backup manifest")
    identity_version(m["identityVersion"])
    files,storage=inspect(root)
    if m["files"]!=files or m["storage"]!=storage:
        raise ValueError("Backup digest mismatch")
    return m


def create(root,destination,identity,commit,provider):
    destination=Path(destination)
    parent=common.private_root(destination.parent)
    if destination.exists() or destination.is_symlink() or destination.resolve()!=destination:
        raise ValueError("Backup destination must be new and canonical")
    identity=Path(identity)
    if not identity.is_absolute() or identity.resolve()!=identity:
        raise ValueError("Expected canonical private identity snapshot")
    common.private_file(identity)
    if re.fullmatch(r"sha256:[a-f0-9]{64}",provider):
        # The production profile requires a real provider DB snapshot.
        from identity_db_snapshot import verified_dump
        with verified_dump(identity,provider):
            pass
    # No service can reserve new content while the root is locked.
    # DB/identity shutdown is an explicit trusted operator attestation;
    # the connection probe detects accidental active DB clients.
    with locked_root(root) as root:
        separate(root,destination)
        separate(root,identity)
        no_other_clients()
        version=int(command("psql","-X","-qAt","-w","-v","ON_ERROR_STOP=1",
                            "-c","SHOW server_version_num").strip())
        require_client_major(version)
        with tempfile.TemporaryDirectory(prefix=".locus-backup-",dir=parent) as temp:
            temporary=Path(temp)
            with (temporary/"postgres.dump").open("xb") as out:
                command("pg_dump","-w","--format=custom",stdout=out)
            command("pg_restore","--list",str(temporary/"postgres.dump"),stdout=subprocess.DEVNULL)
            (temporary/"postgres.dump").chmod(0o600)
            shutil.copyfile(identity,temporary/"identity.tar")
            (temporary/"identity.tar").chmod(0o600)
            archive_objects(root,temporary/"objects.tar")
            no_other_clients()
            m=seal(temporary,commit,provider,version)
            # Same private parent, no concurrent untrusted renames. Never
            # replace an existing bundle, including an empty directory.
            command("mv","-Tn","--",str(temporary),str(destination),stdout=subprocess.DEVNULL)
            if temporary.exists():
                raise ValueError("Backup destination already exists")
            sync_dir(parent)
            return m


def restore_objects(backup,root,commit):
    backup=common.private_root(backup)
    m=verify(backup)
    if m["commit"]!=commit:
        raise ValueError("Restore requires the exact backup checkout")
    with locked_root(root) as root:
        separate(backup,root)
        if any(root.iterdir()):
            raise ValueError("Restore requires an empty provisioned object volume")
        marker=root/MARKER
        with marker.open("x",encoding="ascii") as out:
            os.fchmod(out.fileno(),0o600)
            out.write("offline restore in progress\n")
            out.flush()
            os.fsync(out.fileno())
        sync_dir(root)
        # Leave marker on ANY failure (including power loss). Never silently
        # start against a partially restored volume. Only the operator can
        # discard that failed fresh volume and retry.
        with tarfile.open(backup/"objects.tar","r|") as archive:
            for entry in archive:
                name=PurePosixPath(entry.name)
                parts=name.parts
                if name.is_absolute() or ".." in parts:
                    raise ValueError("Unsafe object restore path")
                if not parts:
                    if not entry.isdir():
                        raise ValueError("Missing restore root")
                    continue
                target=root.joinpath(*parts)
                if entry.isdir() and len(parts)==1 and (SHARD.fullmatch(parts[0]) or parts[0]==".allocation"):
                    target.mkdir(mode=0o700)
                    continue
                if len(parts)!=2 or not SHARD.fullmatch(parts[0]) or not entry.isfile():
                    raise ValueError("Invalid restore member")
                q=QUARANTINE.fullmatch(parts[1])
                key=q[1] if q else parts[1]
                if not HEX.fullmatch(key) or not key.startswith(parts[0]) or not 0<entry.size<=common.MAX_BLOB:
                    raise ValueError("Invalid restored object identity")
                digest=hashlib.sha256()
                total=0
                with archive.extractfile(entry) as source,target.open("xb") as output:
                    os.fchmod(output.fileno(),0o600)
                    while chunk:=source.read(common.CHUNK):
                        total+=len(chunk)
                        digest.update(chunk)
                        output.write(chunk)
                    if total!=entry.size or digest.hexdigest()!=key:
                        raise ValueError("Restored object digest mismatch")
                    output.flush()
                    os.fchmod(output.fileno(),0o400)
                    os.fsync(output.fileno())
        for shard in root.iterdir():
            if shard!=marker:
                sync_dir(shard)
        marker.unlink()
        sync_dir(root)
    return m


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    commands=parser.add_subparsers(dest="action",required=True)
    capture=commands.add_parser("create")
    capture.add_argument("--objects",type=Path,required=True)
    capture.add_argument("--destination",type=Path,required=True)
    capture.add_argument("--identity-tar",type=Path,required=True)
    capture.add_argument("--commit",required=True)
    capture.add_argument("--identity-version",required=True)
    capture.add_argument("--offline",action="store_true",required=True)
    check=commands.add_parser("verify")
    check.add_argument("backup",type=Path)
    restore=commands.add_parser("restore-objects")
    restore.add_argument("backup",type=Path)
    restore.add_argument("--objects",type=Path,required=True)
    restore.add_argument("--commit",required=True)
    restore.add_argument("--offline",action="store_true",required=True)
    args=parser.parse_args()
    os.umask(0o077)
    try:
        if args.action=="create":
            result=create(args.objects,args.destination,args.identity_tar,args.commit,args.identity_version)
        elif args.action=="verify":
            result=verify(args.backup)
            require_client_major(result["postgresVersionNum"],("pg_restore",))
            command("pg_restore","--list",str(args.backup/"postgres.dump"),stdout=subprocess.DEVNULL)
        else:
            result=restore_objects(args.backup,args.objects,args.commit)
        print(json.dumps({"ok":True,"commit":result["commit"],**result["storage"]}))
    except subprocess.CalledProcessError as error:
        tool=Path(error.cmd[0]).name
        parser.exit(1,f"Separated backup client failed: {tool} (exit {error.returncode}).\n")
    except (OSError,ValueError,TypeError,KeyError,AttributeError,tarfile.TarError,subprocess.SubprocessError):
        parser.exit(1,"Separated backup operation failed; inspect private inputs, client version and restore marker offline.\n")


if __name__=="__main__":
    main()
