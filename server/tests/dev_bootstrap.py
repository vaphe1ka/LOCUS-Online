"""Private setup generation, TLS trust boundaries and Compose wiring."""
import json
import os
from pathlib import Path
import re
import shlex
import stat
import subprocess
import sys
import tempfile
import uuid

repo = Path(__file__).resolve().parents[2]
script = repo / "infra/dev/bootstrap.py"
def invoke(root, expected):
    result = subprocess.run([sys.executable, str(script), str(root)],
                            capture_output=True, text=True, timeout=90)
    assert result.returncode == expected, result.stderr
    # Credentials are written only to private files, never stdout.
    assert not result.stdout

with tempfile.TemporaryDirectory() as tmp:
    root = Path(tmp).resolve()
    invoke(root, 0)
    setup = root / "bootstrap"
    assert stat.S_IMODE(setup.stat().st_mode) == 0o700
    envfile = setup / "env.sh"
    env = dict(os.environ)
    for line in envfile.read_text().splitlines():
        name, value = shlex.split(line)[1].split("=", 1)
        env[name] = value
    assert re.fullmatch(r"[a-f0-9]{48}", env["LOCUS_DEV_DB_PASSWORD"])
    subject = str(uuid.UUID(env["LOCUS_DEV_SUBJECT"]))
    assert str(uuid.UUID(env["LOCUS_DEV_DEMO_REQUEST"])) != subject
    realm = json.loads((setup / "identity/realm.json").read_text())
    assert realm["registrationAllowed"] is False
    assert realm["clients"][0]["directAccessGrantsEnabled"] is False
    assert realm["users"][0]["id"] == subject
    password = realm["users"][0]["credentials"][0]["value"]
    assert password in (setup / "login.txt").read_text() and len(password) >= 24
    assert len(realm["users"]) == 2
    second = realm["users"][1]
    assert second["id"] == str(uuid.UUID(env["LOCUS_DEV_SECOND_SUBJECT"])) != subject
    assert second["username"] != realm["users"][0]["username"]
    second_password = second["credentials"][0]["value"]
    assert second_password != password and len(second_password) >= 24
    assert second_password in (setup / "login2.txt").read_text()
    assert second_password not in (setup / "login.txt").read_text()
    assert password not in (setup / "login2.txt").read_text()
    for file in ("env.sh", "login.txt", "login2.txt", "api/tls.key", "identity/tls.key", "identity/realm.json"):
        assert stat.S_IMODE((setup / file).stat().st_mode) == 0o600
    assert not list(setup.rglob("ca.key")) and not list(setup.glob("signing-*"))
    for service in ("identity", "api"):
        cert = setup / service / "tls.crt"
        subprocess.run(["openssl", "verify", "-CAfile", str(setup / "ca.crt"),
                        "-purpose", "sslserver", "-verify_ip", "127.0.0.1", str(cert)],
                       check=True, capture_output=True)
        assert subprocess.run(["openssl", "verify", "-CAfile", str(setup / "ca.crt"),
                               "-verify_ip", "192.0.2.1", str(cert)],
                              capture_output=True).returncode != 0
    assert (setup / "identity/tls.key").read_bytes() != (setup / "api/tls.key").read_bytes()
    before = envfile.read_bytes()
    invoke(root, 1)
    assert before == envfile.read_bytes()
    # Check actual Compose interpolation without printing secret-bearing config.
    for file, service in (("infra/identity/compose.yaml", "identity"),
                          ("infra/dev/compose.yaml", "postgres")):
        config = subprocess.check_output(["docker", "compose", "-f", str(repo / file),
                                          "config", "--format", "json"], env=env, text=True)
        data = json.loads(config)["services"][service]
        assert data["ports"][0]["host_ip"] == "127.0.0.1"
        if service == "identity":
            assert any(v.get("source") == env["LOCUS_DEV_REALM_FILE"] and v.get("read_only")
                       for v in data["volumes"])
    other = root / "nonempty"
    other.mkdir(mode=0o700)
    (other / "keep").write_text("existing data")
    invoke(other, 1)
    assert not (other / "bootstrap").exists()
print("Private bootstrap generation passed.")
