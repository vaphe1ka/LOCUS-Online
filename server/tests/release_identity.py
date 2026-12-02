"""Production realm generation and provider composition contracts."""
import json
import os
from pathlib import Path
import stat
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "infra/release"))
import render_identity

API = "https://api.locus.example.net"
ISSUER = "https://id.locus.example.net/realms/locus"
SMTP = {"host": "smtp.example.net", "port": 587, "from": "noreply@example.net",
        "user": "fixture-user", "password": "fixture-only-secret"}


def reject(fn):
    try:
        fn()
    except (OSError, ValueError, TypeError, render_identity.Failure):
        return
    raise AssertionError("Unsafe identity setting accepted")


realm = render_identity.render(API, ISSUER, SMTP)
assert realm["verifyEmail"] and realm["resetPasswordAllowed"]
assert not realm["registrationAllowed"] and not realm["duplicateEmailsAllowed"]
assert realm["revokeRefreshToken"] and realm["refreshTokenMaxReuse"] == 0
assert realm["accessTokenLifespan"] == 120
assert realm["smtpServer"]["starttls"] == "true" and realm["smtpServer"]["ssl"] == "false"
assert render_identity.render(API, ISSUER, SMTP | {"port": 465})["smtpServer"]["ssl"] == "true"
assert "users" not in realm
client = realm["clients"][0]
assert client["publicClient"] and client["attributes"]["pkce.code.challenge.method"] == "S256"
assert not client["directAccessGrantsEnabled"] and not client["serviceAccountsEnabled"]
assert client["redirectUris"] == ["http://127.0.0.1"]
mapper = realm["clientScopes"][0]["protocolMappers"][0]
assert mapper["config"]["included.custom.audience"] == API
email_mapper=realm["clientScopes"][0]["protocolMappers"][-1]
assert email_mapper["config"]["claim.name"]=="email_verified"
assert email_mapper["config"]["jsonType.label"]=="boolean"
assert email_mapper["config"]["user.attribute"]=="emailVerified"
for settings in (SMTP | {"port": 25}, SMTP | {"port": "587"},
                 SMTP | {"host": "evil.invalid\n"}, SMTP | {"from": "malformed"},
                 SMTP | {"password": ""}, SMTP | {"extra": "unknown"}):
    reject(lambda: render_identity.render(API, ISSUER, settings))
reject(lambda: render_identity.render("http://api.example.net", ISSUER, SMTP))

with tempfile.TemporaryDirectory(prefix="locus-identity-") as raw:
    root = Path(raw)
    smtp = root / "smtp.json"
    smtp.write_text(json.dumps(SMTP), encoding="utf-8")
    smtp.chmod(0o600)
    output = root / "locus-realm.json"
    render_identity.create(output, API, ISSUER, smtp)
    assert stat.S_IMODE(output.stat().st_mode) == 0o600
    assert output.stat().st_nlink == 1
    assert json.loads(output.read_text()) == realm
    reject(lambda: render_identity.create(output, API, ISSUER, smtp))
    output.unlink()
    smtp.chmod(0o644)
    reject(lambda: render_identity.create(output, API, ISSUER, smtp))
    smtp.chmod(0o600)
    link = root / "link.json"
    link.symlink_to(smtp)
    reject(lambda: render_identity.create(output, API, ISSUER, link))
    smtp.write_text('{"host":"one","host":"two"}', encoding="utf-8")
    reject(lambda: render_identity.create(output, API, ISSUER, smtp))

folder = ROOT / "infra/release/identity"
env = dict(os.environ, LOCUS_IDENTITY_IMAGE="sha256:" + "a"*64,
           LOCUS_IDENTITY_ORIGIN="https://id.locus.example.net",
           LOCUS_IDENTITY_PROXY_ADDRESS="172.18.0.1",
           LOCUS_IDENTITY_DB_URL="jdbc:postgresql://db.internal/locus_identity",
           LOCUS_IDENTITY_DB_USER="locus_identity",
           LOCUS_IDENTITY_DB_PASSWORD="fixture-db-secret",
           LOCUS_IDENTITY_BOOTSTRAP_USER="fixture-admin",
           LOCUS_IDENTITY_BOOTSTRAP_PASSWORD="fixture-admin-secret",
           LOCUS_IDENTITY_REALM_FILE="/private/locus-realm.json")
base = ["docker", "compose", "-f", str(folder / "compose.yaml")]
def config(args):
    result = subprocess.run(args + ["config", "--format", "json"], env=env,
                            capture_output=True, check=True, timeout=30)
    return json.loads(result.stdout)["services"]["identity"]

service = config(base)
assert service["command"] == ["start", "--optimized"]
assert service["pull_policy"] == "never"
assert len(service["ports"]) == 1 and service["ports"][0]["host_ip"] == "127.0.0.1"
assert service["ports"][0]["target"] == 8080 and str(service["ports"][0]["published"]) == "5081"
assert service["environment"]["KC_PROXY_TRUSTED_ADDRESSES"] == "172.18.0.1"
assert not any("BOOTSTRAP_ADMIN" in k for k in service["environment"])
assert not service.get("volumes")
bootstrap = config(base + ["-f", str(folder / "compose.bootstrap.yaml")])
assert bootstrap["command"] == ["start", "--optimized", "--import-realm"]
assert bootstrap["environment"]["KC_BOOTSTRAP_ADMIN_USERNAME"] == "fixture-admin"
assert len(bootstrap["volumes"]) == 1 and bootstrap["volumes"][0]["read_only"]
assert "start-dev" not in (folder / "compose.yaml").read_text()
assert "KC_DB=postgres KC_HEALTH_ENABLED=true KC_METRICS_ENABLED=true" in (folder / "Dockerfile").read_text()
print("Production identity realm and isolated optimized-provider composition contracts passed.")
