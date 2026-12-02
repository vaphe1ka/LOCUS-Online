#!/usr/bin/env python3
"""Render an auditable Nginx 1.24+ ingress for the separated deployment.

Output is an http-context include, not a command that starts Nginx.
Certificates must already be provisioned by the operator.
"""
import argparse
import ipaddress
from pathlib import Path
import re
import sys

from preflight import parse_origin, Failure

API_LIMIT = "320m"
IDENTITY_LIMIT = "1m"


def dns_host(origin, issuer=False):
    parsed, host, port = parse_origin(origin, issuer=issuer)
    if port != 443 or parsed != "https://" + host or host != host.lower():
        raise ValueError("Expected a lowercase DNS HTTPS origin on the default port")
    if issuer and origin != parsed + "/realms/locus":
        raise ValueError("Expected the configured locus realm")
    if "." not in host or not re.fullmatch(r"[a-z0-9.-]+", host):
        raise ValueError("Expected a DNS hostname")
    try:
        ipaddress.ip_address(host)
    except ValueError:
        return host
    raise ValueError("DNS hostname required")


def proxy(host, port, path):
    return f"""        proxy_pass http://127.0.0.1:{port}{path};
        proxy_http_version 1.1;
        proxy_set_header Connection "";
        proxy_set_header Host {host};
        proxy_set_header X-Forwarded-Host {host};
        proxy_set_header X-Forwarded-Proto https;
        proxy_set_header X-Forwarded-Port 443;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header Forwarded "";
        proxy_set_header X-Forwarded-Prefix "";
        proxy_set_header X-Original-URL "";
        proxy_set_header X-Rewrite-URL "";
        proxy_redirect off;
        proxy_connect_timeout 3s;
        proxy_send_timeout 30s;
        proxy_read_timeout 210s;
        proxy_buffering off;
        proxy_request_buffering off;
"""


def render(api, issuer, *, cert_root=Path("/etc/letsencrypt/live"),
           listen_http="80", listen_tls="443", api_port=5080, identity_port=5081,
           access_log="/var/log/nginx/locus-edge-access.log",
           error_log="/var/log/nginx/locus-edge-error.log"):
    api_host, identity_host = dns_host(api), dns_host(issuer, issuer=True)
    if api_host == identity_host:
        raise ValueError("Separate API and identity hostnames required")
    # These options are internal fixture parameters, never accepted by the CLI.
    def location(host, port, path, exact=False):
        return ("    location " + ("= " if exact else "^~ ") + path + " {\n" +
                proxy(host, port, path) + "    }\n")

    def server(host, port, limit, kind, routes):
        cert = cert_root / host
        return f"""
server {{
    listen {listen_tls} ssl;
    server_name {host};
    ssl_certificate {cert}/fullchain.pem;
    ssl_certificate_key {cert}/privkey.pem;
    ssl_protocols TLSv1.2 TLSv1.3;
    ssl_session_cache shared:locus_tls:10m;
    ssl_session_timeout 10m;
    ssl_session_tickets off;

    if ($host != {host}) {{ return 421; }}
    if ($ssl_server_name != {host}) {{ return 421; }}
    if ($locus_bad_path) {{ return 400; }}

    server_tokens off;
    access_log {access_log} locus_edge;
    error_log {error_log} crit;
    client_header_timeout 10s;
    client_body_timeout 30s;
    send_timeout 30s;
    keepalive_timeout 30s;
    client_header_buffer_size 1k;
    large_client_header_buffers 4 8k;
    client_max_body_size {limit};
    limit_conn locus_ip_conn {16 if kind == "api" else 8};
    limit_conn locus_host_conn {128 if kind == "api" else 64};
    limit_conn_status 429;
    limit_req zone=locus_{kind}_rate burst={64 if kind == "api" else 24} nodelay;
    limit_req_status 429;

    add_header Strict-Transport-Security "max-age=31536000" always;
    add_header X-Content-Type-Options nosniff always;
    add_header Referrer-Policy no-referrer always;

{routes}    location / {{ return 404; }}
}}
"""

    api_routes = "".join(location(api_host, api_port, p, exact)
                         for p, exact in (("/health/live", True),
                                          ("/health/ready", True),
                                          ("/api/v1/", False)))
    identity_routes = "".join(location(identity_host, identity_port, p, exact)
                             for p, exact in (
        ("/realms/locus/.well-known/openid-configuration", True),
        ("/realms/locus/protocol/openid-connect/", False),
        ("/realms/locus/login-actions/", False),
        ("/realms/locus/account", True),
        ("/realms/locus/account/", False),
        ("/resources/", False)))
    return f"""# Generated LOCUS ingress. Include once inside nginx http {{}}.
# Dedicated public ingress: remove the distribution default virtual host.
# Do not configure real_ip_header from untrusted public requests.
log_format locus_edge '$server_name $request_method $status $body_bytes_sent $request_time';
limit_conn_zone $binary_remote_addr zone=locus_ip_conn:10m;
limit_conn_zone $server_name zone=locus_host_conn:1m;
limit_req_zone $binary_remote_addr zone=locus_api_rate:10m rate=32r/s;
limit_req_zone $binary_remote_addr zone=locus_identity_rate:10m rate=10r/s;

# Only canonical ASCII paths. Queries (including OAuth redirect_uri and
# encoded search terms) are not restricted. Reject ambiguous raw paths
# before proxy_pass replaces the matched prefix with a normalized URI.
map $request_uri $locus_bad_path {{
    default 1;
    "~^[^?]*//" 1;
    "~^[^?]*/[.][.]?(?:/|[?]|$)" 1;
    "~^/[A-Za-z0-9._~/-]*(?:[?].*)?$" 0;
}}

server {{
    listen {listen_http} default_server;
    server_name _;
    access_log off;
    return 444;
}}
server {{
    listen {listen_tls} ssl default_server;
    server_name _;
    access_log off;
    ssl_reject_handshake on;
}}
server {{
    listen {listen_http};
    server_name {api_host};
    access_log off;
    return 308 https://{api_host}$request_uri;
}}
server {{
    listen {listen_http};
    server_name {identity_host};
    access_log off;
    return 308 https://{identity_host}$request_uri;
}}
""" + server(api_host, api_port, API_LIMIT, "api", api_routes) + server(
        identity_host, identity_port, IDENTITY_LIMIT, "identity", identity_routes)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--api", required=True)
    parser.add_argument("--issuer", required=True)
    args = parser.parse_args()
    try:
        sys.stdout.write(render(args.api, args.issuer))
    except (ValueError, Failure):
        parser.exit(1, "Invalid release ingress origins; use distinct canonical HTTPS DNS origins.\n")


if __name__ == "__main__":
    main()
