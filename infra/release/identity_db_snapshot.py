#!/usr/bin/env python3
"""Offline PostgreSQL-backed Keycloak snapshot, packaged in identity.tar.

Use libpq environment/service/pass files for the dedicated provider database.
All identity writers must be stopped throughout capture and restore.
Never use a realm export alone as a backup of stable user IDs/signing keys.
"""
import argparse
import contextlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import tarfile
import tempfile

import separated_backup as backup

MAX_DUMP=64*1024**3
METADATA="identity.json"
DUMP="identity.dump"
FIELDS={"formatVersion","providerImage","postgresVersionNum","realms","users","dump"}


def provider_id(value):
    if not isinstance(value,str) or not re.fullmatch(r"sha256:[a-f0-9]{64}",value):
        raise ValueError("Expected exact immutable provider image ID")
    return value


def scalar(query):
    return backup.command("psql","-X","-qAt","-w","-v","ON_ERROR_STOP=1","-c",query).decode("utf-8").strip()


def db_version():
    version=int(scalar("SHOW server_version_num"))
    if not 150000<=version<1000000:
        raise ValueError("Unsupported PostgreSQL version")
    backup.require_client_major(version)
    return version


def provider_counts():
    # Game DB is deliberately rejected. Require the exact production
    # realm and actual persisted identity tables in the dedicated DB.
    if scalar("SELECT (to_regclass('public.schema_migrations') IS NULL "
              "AND to_regclass('public.realm') IS NOT NULL "
              "AND to_regclass('public.user_entity') IS NOT NULL)::int")!="1":
        raise ValueError("Expected dedicated Keycloak database")
    if scalar("SELECT count(*) FROM public.realm WHERE name='locus'")!="1":
        raise ValueError("Missing or duplicate locus realm")
    return {"realms":int(scalar("SELECT count(*) FROM public.realm")),
            "users":int(scalar("SELECT count(*) FROM public.user_entity"))}


def add_regular(archive,name,path):
    info=tarfile.TarInfo(name)
    info.mode=0o600
    info.size=path.stat().st_size
    with path.open("rb") as stream:
        archive.addfile(info,stream)


def capture(output,provider):
    provider=provider_id(provider)
    output=Path(output)
    parent=backup.common.private_root(output.parent)
    if output.name!="identity.tar" or output.exists() or output.is_symlink():
        raise ValueError("Expected new private identity.tar")
    backup.no_other_clients()
    version=db_version()
    counts=provider_counts()
    with tempfile.TemporaryDirectory(prefix=".identity-capture-",dir=parent) as raw:
        temp=Path(raw)
        dump=temp/DUMP
        with dump.open("xb") as stream:
            backup.command("pg_dump","-w","--format=custom",stdout=stream)
        dump.chmod(0o600)
        if not 0<dump.stat().st_size<=MAX_DUMP:
            raise ValueError("Identity dump size outside budget")
        backup.command("pg_restore","--list",str(dump),stdout=subprocess.DEVNULL)
        backup.no_other_clients()
        if provider_counts()!=counts:
            raise ValueError("Identity database changed during snapshot")
        meta={"formatVersion":1,"providerImage":provider,"postgresVersionNum":version,
              **counts,"dump":backup.common.digest_file(dump)}
        (temp/METADATA).write_text(json.dumps(meta,sort_keys=True)+"\n",encoding="utf-8")
        archive_path=temp/"identity.tar"
        with tarfile.open(archive_path,"w",format=tarfile.PAX_FORMAT) as archive:
            backup.add_directory(archive,".")
            add_regular(archive,METADATA,temp/METADATA)
            add_regular(archive,DUMP,dump)
        archive_path.chmod(0o600)
        with archive_path.open("rb") as stream:
            os.fsync(stream.fileno())
        # Atomic no-overwrite publication in the operator-owned directory.
        os.link(archive_path,output,follow_symlinks=False)
        archive_path.unlink()
        backup.sync_dir(parent)
        return meta


@contextlib.contextmanager
def verified_dump(archive_path,provider,workspace=None):
    provider=provider_id(provider)
    archive_path=Path(archive_path)
    parent=backup.common.private_root(archive_path.parent)
    if archive_path.name!="identity.tar":
        raise ValueError("Expected identity.tar")
    backup.common.private_file(archive_path)
    # Extraction uses only fixed filenames and owner-only temporary files.
    # A full hash of the custom dump is compared before any DB command.
    with tempfile.TemporaryDirectory(prefix=".identity-verify-",dir=workspace or parent) as raw:
        temp=Path(raw)
        with tarfile.open(archive_path,"r|") as archive:
            root=archive.next()
            if root is None or root.name!="." or not root.isdir() or root.mode!=0o700:
                raise ValueError("Invalid identity archive root")
            metadata=archive.next()
            if metadata is None or metadata.name!=METADATA or not metadata.isfile() or metadata.mode!=0o600 or not 0<metadata.size<=16384:
                raise ValueError("Invalid identity snapshot metadata")
            with archive.extractfile(metadata) as stream:
                meta=json.loads(stream.read(),object_pairs_hook=backup.unique)
            if (not isinstance(meta,dict) or set(meta)!=FIELDS or type(meta["formatVersion"]) is not int
                    or meta["formatVersion"]!=1 or meta["providerImage"]!=provider
                    or type(meta["postgresVersionNum"]) is not int or not 150000<=meta["postgresVersionNum"]<1000000
                    or type(meta["realms"]) is not int or not 1<=meta["realms"]<=100000
                    or type(meta["users"]) is not int or meta["users"]<0):
                raise ValueError("Unexpected identity snapshot version")
            entry=archive.next()
            if entry is None or entry.name!=DUMP or not entry.isfile() or entry.mode!=0o600 or not 0<entry.size<=MAX_DUMP:
                raise ValueError("Invalid identity dump member")
            dump=temp/DUMP
            with archive.extractfile(entry) as source,dump.open("xb") as target:
                os.fchmod(target.fileno(),0o600)
                import shutil
                shutil.copyfileobj(source,target,backup.common.CHUNK)
            if archive.next() is not None or backup.common.digest_file(dump)!=meta["dump"]:
                raise ValueError("Identity dump digest or archive inventory mismatch")
        backup.require_client_major(meta["postgresVersionNum"],("pg_restore",))
        backup.command("pg_restore","--list",str(dump),stdout=subprocess.DEVNULL)
        yield meta,dump


def restore(archive_path,provider):
    # No provider process may connect until the operator completes both
    # database and object restore and verifies the whole deployment.
    with verified_dump(archive_path,provider) as (meta,dump):
        backup.no_other_clients()
        version=db_version()
        if version//10000!=meta["postgresVersionNum"]//10000:
            raise ValueError("Restore requires matching PostgreSQL major")
        # Reject any existing user schema objects (including the game DB).
        if scalar("SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace "
                  "WHERE n.nspname NOT IN ('pg_catalog','information_schema') "
                  "AND n.nspname NOT LIKE 'pg_toast%' AND n.nspname NOT LIKE 'pg_temp_%'")!="0":
            raise ValueError("Identity restore requires an empty database")
        backup.command("pg_restore","-w","--no-owner","--no-privileges",
                       "--exit-on-error","--single-transaction","--dbname=",str(dump),
                       stdout=subprocess.DEVNULL)
        backup.no_other_clients()
        if provider_counts()!={"realms":meta["realms"],"users":meta["users"]}:
            raise ValueError("Restored identity counts mismatch; do not activate")
        return meta


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action",choices=("capture","verify","restore"))
    parser.add_argument("archive",type=Path)
    parser.add_argument("--provider-image",required=True)
    parser.add_argument("--offline",action="store_true")
    args=parser.parse_args()
    if args.action!="verify" and not args.offline:
        parser.error("Capture and restore require explicit offline attestation")
    os.umask(0o077)
    try:
        if args.action=="capture":
            meta=capture(args.archive,args.provider_image)
        elif args.action=="restore":
            meta=restore(args.archive,args.provider_image)
        else:
            with verified_dump(args.archive,args.provider_image) as (meta,_):
                pass
        print(json.dumps({"ok":True,"providerImage":meta["providerImage"],
                          "postgresVersionNum":meta["postgresVersionNum"],
                          "realms":meta["realms"],"users":meta["users"]}))
    except (OSError,ValueError,TypeError,KeyError,AttributeError,tarfile.TarError,subprocess.SubprocessError):
        parser.exit(1,"Identity snapshot operation failed; inspect private settings and keep provider offline.\n")


if __name__=="__main__":
    main()
