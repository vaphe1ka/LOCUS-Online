#!/usr/bin/env python3
"""Read-only network preflight from a beta client's actual network.

This does not configure servers, issue credentials, approve deployment,
or test authenticated gameplay. Use the OS trust store; no insecure mode.
"""
import argparse
import ipaddress
import json
import re
import socket
import ssl
import sys
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass

LIMIT = 64 * 1024
REALM = re.compile(r"/realms/[A-Za-z0-9._~-]{1,128}\Z")
LABEL = re.compile(r"[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\Z")


class Failure(Exception):
    pass


def require(condition, message):
    if not condition:
        raise Failure(message)


def parse_origin(url, *, issuer=False):
    require(isinstance(url, str) and len(url) <= 512 and url.startswith("https://")
            and all(33 <= ord(c) <= 126 for c in url), "Expected canonical HTTPS URL")
    try:
        parts = urllib.parse.urlsplit(url)
        port = parts.port
    except ValueError:
        raise Failure("Invalid HTTPS origin") from None
    require(parts.scheme == "https" and parts.hostname and not parts.username
            and parts.username is None and parts.password is None
            and not parts.query and not parts.fragment and "?" not in url and "#" not in url,
            "Invalid HTTPS origin")
    host = parts.hostname
    require(len(host) <= 253 and all(LABEL.fullmatch(s) for s in host.split(".")),
            "Expected ASCII DNS or IPv4 host")
    require(parts.netloc.lower() == host + (f":{port}" if port is not None else "")
            and (port is None or 1 <= port <= 65535), "Noncanonical port or authority")
    if issuer:
        require(REALM.fullmatch(parts.path) and parts.path.rsplit("/", 1)[1] not in (".", ".."),
                "Expected exact Keycloak realm issuer")
    else:
        require(not parts.path, "API must be an origin without path")
    return "https://" + parts.netloc, host, port or 443


def public_addresses(host, port, resolver=socket.getaddrinfo):
    require("." in host and not host.endswith((".localhost", ".local", ".test", ".invalid", ".example")),
            "External deployment requires a public DNS name")
    try:
        ipaddress.ip_address(host)
    except ValueError:
        pass
    else:
        raise Failure("External deployment requires a DNS name, not an IP literal")
    try:
        addresses = {ipaddress.ip_address(row[4][0])
                     for row in resolver(host, port, type=socket.SOCK_STREAM)}
    except (OSError, ValueError):
        raise Failure("Public DNS resolution failed") from None
    require(addresses and all(a.is_global and not a.is_multicast for a in addresses),
            "External DNS resolved to a non-public address")
    return len(addresses)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


@dataclass
class Reply:
    status: int
    headers: dict
    body: bytes


def make_fetch():
    # Ignore ambient HTTP proxy configuration; test the direct network path.
    opener = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), NoRedirect(),
        urllib.request.HTTPSHandler(context=ssl.create_default_context()))
    def fetch(url, method="GET"):
        req = urllib.request.Request(url, method=method,
                                     headers={"Accept": "application/json", "Accept-Encoding": "identity"},
                                     data=b"" if method == "PUT" else None)
        try:
            response = opener.open(req, timeout=8)
        except urllib.error.HTTPError as error:
            response = error
        except (OSError, ValueError):
            raise Failure("Direct HTTPS request or certificate verification failed") from None
        with response:
            try:
                raw = response.read(LIMIT + 1)
            except OSError:
                raise Failure("HTTPS response could not be read") from None
            require(len(raw) <= LIMIT, "Response exceeds preflight budget")
            return Reply(response.code, {k.lower(): v for k, v in response.headers.items()}, raw)
    return fetch


def object_reply(reply, message, *, no_store=False):
    require(reply.status == 200 and
            reply.headers.get("content-type", "").split(";", 1)[0].strip().lower() == "application/json",
            message)
    if no_store:
        require(reply.headers.get("cache-control", "").lower() == "no-store",
                "Private or service response is cacheable")
    def unique(pairs):
        result = {}
        for key, value in pairs:
            require(key not in result, "Duplicate JSON property")
            result[key] = value
        return result
    try:
        value = json.loads(reply.body, object_pairs_hook=unique)
    except (ValueError, UnicodeError, RecursionError):
        raise Failure(message) from None
    require(isinstance(value, dict), message)
    return value


def check(issuer, api, schema, mode, *, external, fetch, resolver=socket.getaddrinfo):
    issuer_origin, identity_host, identity_port = parse_origin(issuer, issuer=True)
    _, api_host, api_port = parse_origin(api)
    require(issuer_origin != api, "Identity and API require separate origins")
    if external:
        public_addresses(identity_host, identity_port, resolver)
        public_addresses(api_host, api_port, resolver)
    require(type(schema) is int and schema >= 1 and mode in ("online", "read-only"),
            "Invalid expected deployment state")

    meta = object_reply(fetch(issuer + "/.well-known/openid-configuration"),
                        "OIDC discovery failed")
    require(meta.get("issuer") == issuer, "OIDC issuer mismatch")
    for field, suffix in (("authorization_endpoint", "auth"), ("token_endpoint", "token"),
                          ("revocation_endpoint", "revoke"), ("jwks_uri", "certs")):
        require(meta.get(field) == issuer + "/protocol/openid-connect/" + suffix,
                "Unexpected OIDC endpoint origin/path")
    require(meta.get("authorization_response_iss_parameter_supported") is True
            and isinstance(meta.get("code_challenge_methods_supported"), list)
            and "S256" in meta["code_challenge_methods_supported"]
            and isinstance(meta.get("response_types_supported"), list)
            and "code" in meta["response_types_supported"], "Missing native OAuth security contract")
    keys = object_reply(fetch(meta["jwks_uri"]), "JWKS unavailable").get("keys")
    require(isinstance(keys, list) and 1 <= len(keys) <= 32
            and all(isinstance(k, dict) and not any(p in k for p in ("d", "p", "q", "dp", "dq", "qi", "k"))
                    for k in keys)
            and any(k.get("kty") == "RSA" and k.get("use", "sig") == "sig"
                    and k.get("alg", "RS256") == "RS256"
                    and isinstance(k.get("kid"), str) and k["kid"]
                    and isinstance(k.get("n"), str) and k["n"]
                    and isinstance(k.get("e"), str) and k["e"] for k in keys),
            "No usable public RS256 key or unexpected key material")
    ready = object_reply(fetch(api + "/health/ready"), "API readiness unavailable")
    require(ready.get("status") == "ready" and type(ready.get("schemaVersion")) is int
            and ready["schemaVersion"] == schema, "API schema mismatch")
    state = object_reply(fetch(api + "/api/v1/service"), "Service mode unavailable", no_store=True)
    retry = state.get("retryAfterSeconds")
    require(state.get("mode") == mode and type(retry) is int
            and (retry == 0 if mode == "online" else 1 <= retry <= 3600),
            "Unexpected service mode")
    catalog = object_reply(fetch(api + "/api/v1/maps?limit=1"), "Public catalog unavailable")
    require(isinstance(catalog.get("items"), list) and len(catalog["items"]) <= 1,
            "Unexpected catalog shape")
    for path in ("/api/v1/me", "/api/v1/account/privacy", "/api/v1/moderation/capabilities"):
        response = fetch(api + path)
        require(response.status == 401 and response.headers.get("www-authenticate", "").startswith("Bearer")
                and response.headers.get("cache-control", "") == "no-store",
                "Private route does not enforce bearer authentication")
    if mode == "read-only":
        # No credentials or real target: the global mutation gate must win.
        response = fetch(api + "/api/v1/preflight-nonexistent-mutation", "PUT")
        require(response.status == 503 and response.headers.get("retry-after") == str(retry)
                and response.headers.get("cache-control") == "no-store",
                "Read-only mutation gate unavailable")
    if external:
        # A redirect/login page is not adequate admin ingress isolation.
        for path in ("/admin/", "/admin/realms"):
            require(fetch(issuer_origin + path).status in (403, 404),
                    "Public identity admin ingress is exposed")
    return {"ok": True, "scope": "external" if external else "private",
            "schemaVersion": schema, "mode": mode,
            "checks": ["https", "issuer", "pkce", "jwks", "schema", "catalog",
                       "anonymous-auth-boundary"] +
                      (["read-only-gate"] if mode == "read-only" else []) +
                      (["public-dns", "admin-ingress"] if external else [])}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--issuer", required=True)
    parser.add_argument("--api", required=True)
    parser.add_argument("--schema", required=True, type=int)
    parser.add_argument("--mode", choices=("online", "read-only"), default="read-only")
    parser.add_argument("--private", action="store_true", help="Allow private DNS/loopback; still verify TLS")
    args = parser.parse_args()
    try:
        result = check(args.issuer, args.api, args.schema, args.mode,
                       external=not args.private, fetch=make_fetch())
    except Failure as error:
        print(json.dumps({"ok": False, "error": str(error)}))
        return 1
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == "__main__":
    sys.exit(main())
