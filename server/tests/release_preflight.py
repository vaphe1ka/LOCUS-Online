"""Deterministic network-boundary contract tests; no real DNS or secrets."""
import importlib.util
import json
from pathlib import Path
import sys

path = Path(__file__).resolve().parents[2] / "infra/release/preflight.py"
spec = importlib.util.spec_from_file_location("preflight", path)
preflight = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = preflight
spec.loader.exec_module(preflight)

issuer = "https://id.locus.example.net/realms/locus"
api = "https://api.locus.example.net"
origin = issuer.split("/realms/")[0]
metadata = {"issuer": issuer, "authorization_response_iss_parameter_supported": True,
            "code_challenge_methods_supported": ["S256"], "response_types_supported": ["code"]}
for field, suffix in (("authorization_endpoint", "auth"), ("token_endpoint", "token"),
                      ("revocation_endpoint", "revoke"), ("jwks_uri", "certs")):
    metadata[field] = issuer + "/protocol/openid-connect/" + suffix
def reply(data, **headers):
    return preflight.Reply(200, {"content-type": "application/json", **headers}, json.dumps(data).encode())
private = preflight.Reply(401, {"www-authenticate": "Bearer", "cache-control": "no-store"}, b"")
responses = {
    (issuer + "/.well-known/openid-configuration", "GET"): reply(metadata),
    (metadata["jwks_uri"], "GET"): reply({"keys": [{"kid": "ci", "alg": "RS256", "kty": "RSA", "n": "fixture", "e": "AQAB"}]}),
    (api + "/health/ready", "GET"): reply({"status": "ready", "schemaVersion": 36}),
    (api + "/api/v1/service", "GET"): reply({"mode": "read-only", "retryAfterSeconds": 120}, **{"cache-control": "no-store"}),
    (api + "/api/v1/maps?limit=1", "GET"): reply({"items": [], "next": None}),
    (api + "/api/v1/preflight-nonexistent-mutation", "PUT"): preflight.Reply(503, {"retry-after": "120", "cache-control": "no-store"}, b""),
}
for endpoint in ("/api/v1/me", "/api/v1/account/privacy", "/api/v1/moderation/capabilities"):
    responses[(api + endpoint, "GET")] = private
for endpoint in ("/admin/", "/admin/realms"):
    responses[(origin + endpoint, "GET")] = preflight.Reply(404, {}, b"")
def dns(host, port, **kwargs):
    return [(None, None, None, None, ("8.8.8.8", port))]
def run(overrides=None, **options):
    mapping = responses | (overrides or {})
    args = dict(issuer=issuer, api=api, schema=36, mode="read-only", external=True,
                resolver=dns, fetch=lambda url, method="GET": mapping[(url, method)])
    return preflight.check(**(args | options))
def rejects(overrides=None, **options):
    try:
        run(overrides, **options)
    except preflight.Failure:
        return
    raise AssertionError("Unsafe deployment accepted")

assert run()["ok"]
rejects({(origin + "/admin/", "GET"): preflight.Reply(302, {"location": "/login"}, b"")})
rejects({(api + "/api/v1/me", "GET"): reply({"id": "public"})})
rejects({(api + "/api/v1/service", "GET"): reply({"mode": "read-only", "retryAfterSeconds": 120})})
rejects({(issuer + "/.well-known/openid-configuration", "GET"):
         reply(metadata | {"token_endpoint": "https://other.example.net/token"})})
rejects({(metadata["jwks_uri"], "GET"):
         reply({"keys": [{"kty": "RSA", "kid": "ci", "n": "fixture", "e": "AQAB", "d": "secret"}]})})
rejects({(api + "/api/v1/preflight-nonexistent-mutation", "PUT"): preflight.Reply(401, {}, b"")})
rejects(schema=35)
rejects(mode="online")
rejects(resolver=lambda *a, **k: [(None, None, None, None, ("127.0.0.1", 443))])
for bad in ("http://example.net", "https://user@example.net", "https://example.net:0443",
            "https://example.net/path", "https://example.net?", "https://example.net#"):
    rejects(api=bad)
assert run(external=False)["scope"] == "private"
assert run({(api + "/api/v1/service", "GET"):
            reply({"mode": "online", "retryAfterSeconds": 0}, **{"cache-control": "no-store"})},
           mode="online")["ok"]
print("Release preflight origin, TLS-response, OIDC and public boundary contracts passed.")
