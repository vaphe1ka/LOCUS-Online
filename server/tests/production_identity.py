"""Optimized provider + dedicated PostgreSQL + actual Nginx + game JWT checks.

Disposable CI only. No external SMTP or live accounts, no public listeners.
"""
import json
import os
from pathlib import Path
import secrets
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import uuid

REPO=Path(__file__).resolve().parents[2]
sys.path.insert(0,str(REPO/"infra/release"))
import render_edge
import render_identity

API="https://api.locus.test"
IDENTITY="https://id.locus.test"
ISSUER=IDENTITY+"/realms/locus"
FOLDER=REPO/"infra/release/identity"
PROJECT="locus-production-identity-ci"
NETWORK=PROJECT+"-net"
DB="locus_identity_prod_ci"
ROLE=DB
ADMIN=dict(os.environ,PGHOST="127.0.0.1",PGPORT="5432",PGUSER="locus",PGDATABASE="locus")


def run(*args,env=None,timeout=60,output=False):
    p=subprocess.run(args,env=env,stdout=subprocess.PIPE if output else subprocess.DEVNULL,
                     stderr=subprocess.PIPE,text=True,timeout=timeout)
    if p.returncode:
        # Never print generated credentials, provider import, command args,
        # or response bodies. The failing operation is enough for CI triage.
        raise RuntimeError(f"Fixture operation failed: {args[0]} ({p.returncode})")
    return p.stdout.strip() if output else None


def sql(statement):
    return run("psql","-X","-qAt","-w","-v","ON_ERROR_STOP=1","-c",statement,
               env=ADMIN,output=True)


def get(url):
    with urllib.request.urlopen(url,timeout=3) as response:
        return json.load(response)


def wait_provider():
    for _ in range(120):
        try:
            meta=get(ISSUER+"/.well-known/openid-configuration")
            assert meta["issuer"]==ISSUER
            return meta
        except (OSError,urllib.error.URLError):
            time.sleep(1)
    raise RuntimeError("Optimized production provider discovery unavailable")


def execute(dll,root):
    password=secrets.token_hex(24)
    role_created=False
    db_created=False
    network_created=False
    nginx=None
    compose=None
    trust="/usr/local/share/ca-certificates/locus-production-ci.crt"
    try:
        # Dedicated provider database and role; game runtime login is not
        # reused or included in the provider's environment.
        sql(f"CREATE ROLE {ROLE} LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION")
        role_created=True
        sql(f"CREATE DATABASE {DB} OWNER {ROLE}")
        db_created=True
        sql(f"REVOKE ALL ON DATABASE {DB} FROM PUBLIC")
        run("docker","network","create",NETWORK)
        network_created=True
        gateway=run("docker","network","inspect","--format","{{(index .IPAM.Config 0).Gateway}}",NETWORK,output=True)
        import ipaddress
        ipaddress.IPv4Address(gateway)

        setup=root/"bootstrap"/"identity"
        setup.mkdir(parents=True)
        realm=render_identity.render(API,ISSUER,{"host":"smtp.example.test","port":587,
                    "from":"noreply@example.test","user":"fixture","password":secrets.token_urlsafe(32)})
        realm["users"]=[{"id":str(uuid.uuid4()),"username":f"prodci{i}","enabled":True,
                        "firstName":"LOCUS","lastName":"Tester","email":f"prodci{i}@example.test",
                        "emailVerified":True,"credentials":[{"type":"password","value":secrets.token_urlsafe(24),"temporary":False}]}
                        for i in (1,2)]
        realm_path=setup/"realm.json"
        realm_path.write_text(json.dumps(realm),encoding="utf-8")
        realm_path.chmod(0o600)
        # Bind mounts use the inode's permissions, not host parent traversal.
        # Keycloak's container user is UID 1000/group 0.
        run("sudo","chgrp","0",str(realm_path))
        realm_path.chmod(0o640)
        run("docker","build","-t",PROJECT,str(FOLDER),timeout=240)
        image=run("docker","image","inspect","--format","{{.Id}}",PROJECT,output=True)
        env=dict(os.environ,LOCUS_IDENTITY_IMAGE=image,LOCUS_IDENTITY_ORIGIN=IDENTITY,
                 LOCUS_IDENTITY_PROXY_ADDRESS=gateway,
                 LOCUS_IDENTITY_DB_URL=f"jdbc:postgresql://{gateway}:5432/{DB}",
                 LOCUS_IDENTITY_DB_USER=ROLE,LOCUS_IDENTITY_DB_PASSWORD=password,
                 LOCUS_IDENTITY_BOOTSTRAP_USER="fixture-admin",
                 LOCUS_IDENTITY_BOOTSTRAP_PASSWORD=secrets.token_urlsafe(32),
                 LOCUS_IDENTITY_REALM_FILE=str(realm_path))
        override=root/"network.yaml"
        override.write_text(f"networks:\n  default:\n    external: true\n    name: {NETWORK}\n",encoding="utf-8")
        base=["docker","compose","-p",PROJECT,"-f",str(FOLDER/"compose.yaml"),"-f",str(override)]
        bootstrap=base+["-f",str(FOLDER/"compose.bootstrap.yaml")]
        compose=(base,env)
        run(*bootstrap,"up","-d",env=env,timeout=90)

        # Real TLS edge with fixture DNS and an OS-trusted certificate,
        # never certificate bypass. All listeners bind loopback only.
        certs=root/"certs"
        certs.mkdir()
        certificate=root/"tls.crt"
        key=root/"tls.key"
        run("openssl","req","-x509","-newkey","rsa:2048","-nodes","-days","1",
            "-subj","/CN=id.locus.test","-addext","subjectAltName=DNS:id.locus.test,DNS:api.locus.test",
            "-addext","basicConstraints=critical,CA:TRUE","-keyout",str(key),"-out",str(certificate))
        for host in ("id.locus.test","api.locus.test"):
            directory=certs/host
            directory.mkdir()
            shutil.copyfile(certificate,directory/"fullchain.pem")
            shutil.copyfile(key,directory/"privkey.pem")
        run("sudo","cp",str(certificate),trust)
        run("sudo","update-ca-certificates",timeout=90)
        # Fixture names are reserved .test and resolve only locally.
        subprocess.run(["sudo","tee","-a","/etc/hosts"],input="\n127.0.0.1 id.locus.test api.locus.test # LOCUS production fixture\n",
                       text=True,stdout=subprocess.DEVNULL,check=True)
        edge=root/"edge.conf"
        edge.write_text(render_edge.render(API,ISSUER,cert_root=certs,
            listen_http="127.0.0.1:5082",listen_tls="127.0.0.1:443",
            access_log=str(root/"access.log"),error_log=str(root/"error.log")),encoding="utf-8")
        config=root/"nginx.conf"
        config.write_text(f"""worker_processes 1;
pid {root}/nginx.pid;
error_log stderr crit;
events {{ worker_connections 128; }}
http {{
    client_body_temp_path {root}/body;
    proxy_temp_path {root}/proxy;
    include {edge};
}}
""",encoding="utf-8")
        # CI-only permission for binding a low loopback port without root.
        old_port=run("sysctl","-n","net.ipv4.ip_unprivileged_port_start",output=True)
        run("sudo","sysctl","-w","net.ipv4.ip_unprivileged_port_start=0")
        try:
            command=["nginx","-p",str(root)+"/","-c",str(config)]
            run(*command,"-t")
            nginx=subprocess.Popen(command+["-g","daemon off;"],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            meta=wait_provider()
            for path in ("/admin/","/admin/realms","/realms/master/account/"):
                try:
                    get(IDENTITY+path)
                except urllib.error.HTTPError as error:
                    assert error.code==404
                else:
                    raise AssertionError("Unexpected public admin route")
            # Verify real browser code + PKCE, production claims and game
            # invitation/refresh/revoke through the same actual edge.
            subprocess.run([sys.executable,str(REPO/"server/tests/keycloak.py"),str(dll),str(root),"--production"],
                           check=True,timeout=240)
            proof=json.loads((root/"identity-proof.json").read_text())
            # Recreate with base compose only; credentials/import are no
            # longer mounted. Persisted signing keys and immutable subjects
            # must survive the transition.
            run(*base,"up","-d","--force-recreate",env=env,timeout=90)
            meta=wait_provider()
            keys=get(meta["jwks_uri"])["keys"]
            assert sorted(k["kid"] for k in keys)==proof["keyIds"]
            provider_env=dict(ADMIN,PGDATABASE=DB)
            result=run("psql","-X","-qAt","-w","-v","ON_ERROR_STOP=1","-c",
                        "SELECT id FROM public.user_entity WHERE username IN ('prodci1','prodci2') ORDER BY id",
                        env=provider_env,output=True)
            assert result.splitlines()==sorted([proof["subject"],proof["secondSubject"]])
            # Verify the running provider is healthy and has no import mount.
            container=run(*base,"ps","-q","identity",env=env,output=True)
            for _ in range(30):
                health=run("docker","inspect","--format","{{.State.Health.Status}}",container,output=True)
                if health=="healthy":
                    break
                time.sleep(2)
            else:
                raise RuntimeError("Optimized provider health probe failed")
            mounts=json.loads(run("docker","inspect","--format","{{json .Mounts}}",container,output=True))
            assert all(m["Destination"]!="/opt/keycloak/data/import/locus-realm.json" for m in mounts)
        finally:
            run("sudo","sysctl","-w","net.ipv4.ip_unprivileged_port_start="+old_port)
    finally:
        if nginx is not None:
            nginx.terminate()
            try:
                nginx.wait(timeout=10)
            except subprocess.TimeoutExpired:
                nginx.kill();nginx.wait(timeout=5)
        if compose is not None:
            base,env=compose
            run(*base,"down","--remove-orphans",env=env,timeout=90)
        if network_created:
            run("docker","network","rm",NETWORK)
        if db_created:
            sql(f"DROP DATABASE {DB} WITH (FORCE)")
        if role_created:
            sql(f"DROP ROLE {ROLE}")
        if Path(trust).exists():
            run("sudo","rm","-f",trust)
            run("sudo","update-ca-certificates",timeout=90)
        run("sudo","sed","-i","/ # LOCUS production fixture$/d","/etc/hosts")


if __name__=="__main__":
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="locus-production-ci-") as raw:
        execute(Path(sys.argv[1]).resolve(),Path(raw))
    print("Optimized PostgreSQL identity, real TLS edge, production JWT admission and bootstrap removal passed.")
