#!/usr/bin/env python3
"""Generate a private first-install realm; never modify a running provider."""
import argparse
import copy
import json
import os
from pathlib import Path
import re
import stat

from render_edge import dns_host
from preflight import Failure

BASE = Path(__file__).resolve().parents[1] / "identity/locus-realm.json"
SMTP_KEYS = {"host", "port", "from", "user", "password"}
DOMAIN = re.compile(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+\Z")
EMAIL = re.compile(r"[A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9.-]+\Z")


def private_parent(path):
    if not path.is_absolute() or path.parent.resolve() != path.parent:
        raise ValueError("Expected a canonical absolute private path")
    info = path.parent.stat()
    if info.st_uid != os.getuid() or stat.S_IMODE(info.st_mode) != 0o700:
        raise ValueError("Directory must be owned by the operator with mode 0700")


def read_smtp(path):
    private_parent(path)
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW)
    with os.fdopen(fd, "rb") as stream:
        info = os.fstat(stream.fileno())
        if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or
                stat.S_IMODE(info.st_mode) != 0o600 or info.st_nlink != 1 or info.st_size > 16384):
            raise ValueError("SMTP settings must be an exclusive private regular file")
        data = stream.read(16385)
        if len(data) > 16384:
            raise ValueError("SMTP settings exceed budget")
    def unique(pairs):
        values = {}
        for key, value in pairs:
            if key in values:
                raise ValueError("Duplicate SMTP setting")
            values[key] = value
        return values
    return json.loads(data, object_pairs_hook=unique)


def render(api, issuer, smtp):
    if dns_host(api) == dns_host(issuer, issuer=True):
        raise ValueError("Separate API and identity origins required")
    if not isinstance(smtp, dict) or set(smtp) != SMTP_KEYS:
        raise ValueError("Unexpected SMTP settings")
    host, port, sender, user, password = (smtp[key] for key in ("host", "port", "from", "user", "password"))
    if not isinstance(host, str) or len(host) > 253 or not DOMAIN.fullmatch(host):
        raise ValueError("Expected SMTP TLS DNS hostname")
    if type(port) is not int or port not in (465, 587):
        raise ValueError("SMTP must use implicit TLS (465) or STARTTLS (587)")
    if not isinstance(sender, str) or len(sender) > 254 or not EMAIL.fullmatch(sender):
        raise ValueError("Invalid SMTP sender")
    for value, maximum in ((user, 254), (password, 1024)):
        if not isinstance(value, str) or not value or len(value) > maximum or any(ord(c) < 32 or ord(c) == 127 for c in value):
            raise ValueError("Invalid SMTP credential")
    realm = json.loads(BASE.read_text(encoding="utf-8"))
    if "users" in realm or "smtpServer" in realm or realm["realm"] != "locus":
        raise ValueError("Unexpected base realm content")
    realm.update({
        "registrationAllowed": False,
        "verifyEmail": True,
        "resetPasswordAllowed": True,
        "duplicateEmailsAllowed": False,
        "passwordPolicy": "length(12) and notUsername and notEmail and passwordHistory(3)",
        "actionTokenGeneratedByUserLifespan": 900,
        "actionTokenGeneratedByAdminLifespan": 3600,
        "smtpServer": {
            "host": host, "port": str(port), "from": sender, "fromDisplayName": "LOCUS",
            "auth": "true", "user": user, "password": password,
            "ssl": "true" if port == 465 else "false",
            "starttls": "true" if port == 587 else "false",
        },
    })
    mappers = [mapper for scope in realm["clientScopes"] if scope["name"] == "locus.player"
               for mapper in scope["protocolMappers"] if mapper["protocolMapper"] == "oidc-audience-mapper"]
    if len(mappers) != 1:
        raise ValueError("Unexpected API audience mapper")
    mappers[0]["config"]["included.custom.audience"] = api
    scope=next(s for s in realm["clientScopes"] if s["name"]=="locus.player")
    scope["protocolMappers"].append({
        "name":"LOCUS verified email flag",
        "protocol":"openid-connect",
        "protocolMapper":"oidc-usermodel-property-mapper",
        "consentRequired":False,
        "config":{"user.attribute":"emailVerified","claim.name":"email_verified",
                  "jsonType.label":"boolean","access.token.claim":"true",
                  "id.token.claim":"false","introspection.token.claim":"true"},
    })
    return realm


def create(output, api, issuer, smtp_path):
    private_parent(output)
    if output.name != "locus-realm.json":
        raise ValueError("Expected locus-realm.json import filename")
    realm = render(api, issuer, read_smtp(smtp_path))
    # Write a temporary owner-only file and publish without overwriting an
    # existing import. Never print the generated document or credentials.
    import tempfile
    fd, temp = tempfile.mkstemp(prefix=".locus-realm-", dir=output.parent)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as stream:
            json.dump(realm, stream, ensure_ascii=False, indent=2)
            stream.write("\n")
            stream.flush()
            os.fsync(stream.fileno())
        os.link(temp, output, follow_symlinks=False)
        directory = os.open(output.parent, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(directory)
        finally:
            os.close(directory)
    finally:
        os.unlink(temp)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--api", required=True)
    parser.add_argument("--issuer", required=True)
    parser.add_argument("--smtp", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    try:
        create(args.output, args.api, args.issuer, args.smtp)
    except (OSError, ValueError, TypeError, KeyError, Failure):
        parser.exit(1, "Identity import generation failed; inspect private settings and output path.\n")
    print("Private first-install realm created; SMTP delivery and provider acceptance are still required.")


if __name__ == "__main__":
    main()
