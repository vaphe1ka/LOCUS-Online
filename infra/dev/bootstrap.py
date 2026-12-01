"""Generate private, disposable playtest identity and TLS material.
Never changes OS trust, provisions real accounts or overwrites an existing setup.
"""
import json
import os
from pathlib import Path
import secrets
import shlex
import stat
import subprocess
import sys
import tempfile
import uuid

REPO = Path(__file__).resolve().parents[2]

def write(path, data, mode=0o600):
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, mode)
    with os.fdopen(fd, "w", encoding="utf-8") as f:
        f.write(data)

def openssl(*args):
    subprocess.run(["openssl", *map(str, args)], check=True,
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30)

def generate(root):
    os.umask(0o077)
    root = Path(root)
    if (not root.is_absolute() or root.resolve() != root or
            root.stat().st_uid != os.getuid() or
            stat.S_IMODE(root.stat().st_mode) != 0o700):
        raise ValueError("Expected a canonical owner-only playtest root")
    if any(root.iterdir()):
        raise ValueError("Automatic bootstrap requires an empty root")
    target = root / "bootstrap"
    # Exclusive directory creation; an interrupted generation must be
    # inspected rather than silently replacing credentials or certificates.
    target.mkdir(mode=0o700)
    identity = target / "identity"
    api = target / "api"
    identity.mkdir()
    api.mkdir()
    ca = target / "ca.crt"
    # Discard the ephemeral CA signing key once both leaves are issued.
    # Only the public CA cert is intended to cross the WSL boundary.
    with tempfile.TemporaryDirectory(dir=target, prefix="signing-") as tmp:
        tmp = Path(tmp)
        key = tmp / "ca.key"
        openssl("req", "-x509", "-newkey", "rsa:3072", "-nodes",
                "-days", "90", "-sha256", "-subj", "/CN=LOCUS private playtest CA",
                "-addext", "basicConstraints=critical,CA:TRUE,pathlen:0",
                "-addext", "keyUsage=critical,keyCertSign,cRLSign",
                "-keyout", key, "-out", ca)
        ext = tmp / "leaf.ext"
        write(ext, "basicConstraints=critical,CA:FALSE\n"
                   "keyUsage=critical,digitalSignature,keyEncipherment\n"
                   "extendedKeyUsage=serverAuth\nsubjectAltName=IP:127.0.0.1\n")
        for folder, service in ((identity, "identity"), (api, "API")):
            csr = tmp / (service + ".csr")
            openssl("req", "-new", "-newkey", "rsa:2048", "-nodes",
                    "-subj", "/CN=LOCUS private " + service,
                    "-keyout", folder / "tls.key", "-out", csr)
            openssl("x509", "-req", "-in", csr, "-CA", ca, "-CAkey", key,
                    "-set_serial", "0x" + secrets.token_hex(16), "-days", "89",
                    "-sha256", "-extfile", ext, "-out", folder / "tls.crt")
            openssl("verify", "-CAfile", ca, "-purpose", "sslserver",
                    "-verify_ip", "127.0.0.1", folder / "tls.crt")
    subject = str(uuid.uuid4())
    username = "playtester"
    password = secrets.token_urlsafe(24)
    realm = json.loads((REPO / "infra/identity/locus-realm.json").read_text(encoding="utf-8"))
    second_subject = str(uuid.uuid4())
    second_username = "playtester2"
    second_password = secrets.token_urlsafe(24)
    realm["users"] = [
        {"id": account_subject, "username": account_name, "enabled": True,
         "firstName": "LOCUS", "lastName": "Tester",
         "email": account_name + "@example.test", "emailVerified": True,
         "credentials": [{"type": "password", "value": account_password, "temporary": False}]}
        for account_subject, account_name, account_password in (
            (subject, username, password),
            (second_subject, second_username, second_password),
        )
    ]
    write(identity / "realm.json", json.dumps(realm))
    values = {
        "LOCUS_DEV_DB_PASSWORD": secrets.token_hex(24),
        "LOCUS_IDENTITY_ADMIN": "local-admin",
        "LOCUS_IDENTITY_PASSWORD": secrets.token_urlsafe(32),
        "LOCUS_IDENTITY_TLS_DIR": str(identity),
        "LOCUS_DEV_REALM_FILE": str(identity / "realm.json"),
        "LOCUS_DEV_API_CERT": str(api / "tls.crt"),
        "LOCUS_DEV_API_KEY": str(api / "tls.key"),
        "LOCUS_DEV_SUBJECT": subject,
        "LOCUS_DEV_SECOND_SUBJECT": second_subject,
        "LOCUS_DEV_DEMO_REQUEST": str(uuid.uuid4()),
    }
    write(target / "env.sh", "".join("export " + k + "=" + shlex.quote(v) + "\n"
                                      for k, v in values.items()))
    write(target / "login.txt", "Username: " + username + "\nPassword: " + password + "\n")
    write(target / "login2.txt", "Username: " + second_username + "\nPassword: " + second_password + "\n")
    write(target / "generated", "1\n")
    return target

if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("Usage: bootstrap.py PRIVATE_ROOT")
    try:
        generate(sys.argv[1])
    except (OSError, ValueError, subprocess.SubprocessError):
        raise SystemExit("Playtest bootstrap failed; inspect the private directory before retrying.")
