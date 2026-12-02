"""Real TLS Nginx ingress against private loopback HTTP fixtures."""
import contextlib
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import threading
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "infra/release"))
import render_edge

API = "api.locus.example.net"
IDENTITY = "id.locus.example.net"
API_ORIGIN = "https://" + API
ISSUER = "https://" + IDENTITY + "/realms/locus"


class Upstream(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_):
        pass

    def do_GET(self):
        self.reply()

    def do_PUT(self):
        self.reply()

    def reply(self):
        size = int(self.headers.get("Content-Length", "0"))
        assert 0 <= size <= 1024
        data = self.rfile.read(size)
        body = json.dumps({
            "path": self.path, "method": self.command, "body": data.decode("ascii"),
            "host": self.headers.get("Host"),
            "forwardedFor": self.headers.get("X-Forwarded-For"),
            "forwardedHost": self.headers.get("X-Forwarded-Host"),
            "forwardedProto": self.headers.get("X-Forwarded-Proto"),
            "forwardedPort": self.headers.get("X-Forwarded-Port"),
            "forwarded": self.headers.get("Forwarded"),
            "rewrite": self.headers.get("X-Original-URL"),
            "authorization": self.headers.get("Authorization"),
            "upstream": self.server.server_port,
        }).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


@contextlib.contextmanager
def upstream():
    server = ThreadingHTTPServer(("127.0.0.1", 0), Upstream)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield server.server_port
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=3)


def port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def verify():
    nginx = shutil.which("nginx")
    assert nginx, "Nginx is required for the release edge fixture"
    for api, issuer in ((ISSUER, ISSUER), (API_ORIGIN, API_ORIGIN + "/realms/locus"),
                        ("https://127.0.0.1", ISSUER),
                        (API_ORIGIN + ":8443", ISSUER),
                        (API_ORIGIN + "/evil", ISSUER),
                        (API_ORIGIN, ISSUER + "/other")):
        try:
            render_edge.render(api, issuer)
        except (ValueError, render_edge.Failure):
            pass
        else:
            raise AssertionError("Invalid public origins accepted")

    with tempfile.TemporaryDirectory(prefix="locus-edge-") as raw, \
            upstream() as api_port, upstream() as identity_port:
        root = Path(raw)
        certs = root / "certs"
        certs.mkdir()
        certificate = root / "certificate.pem"
        key = root / "key.pem"
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048",
                        "-nodes", "-days", "1", "-subj", "/CN=" + API,
                        "-addext", "subjectAltName=DNS:" + API + ",DNS:" + IDENTITY,
                        "-keyout", str(key), "-out", str(certificate)],
                       check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for host in (API, IDENTITY):
            directory = certs / host
            directory.mkdir()
            shutil.copyfile(certificate, directory / "fullchain.pem")
            shutil.copyfile(key, directory / "privkey.pem")
        plain, tls = port(), port()
        while tls == plain:
            tls = port()
        edge = root / "edge.conf"
        access_log = root / "access.log"
        edge.write_text(render_edge.render(API_ORIGIN, ISSUER, cert_root=certs,
            listen_http=f"127.0.0.1:{plain}", listen_tls=f"127.0.0.1:{tls}",
            api_port=api_port, identity_port=identity_port,
            access_log=str(access_log), error_log=str(root / "error.log")),
            encoding="utf-8")
        config = root / "nginx.conf"
        config.write_text(f"""worker_processes 1;
pid {root}/nginx.pid;
error_log stderr crit;
events {{ worker_connections 128; }}
http {{
    client_body_temp_path {root}/body;
    proxy_temp_path {root}/proxy;
    include {edge};
}}
""", encoding="utf-8")
        command = [nginx, "-p", str(root) + "/", "-c", str(config)]
        subprocess.run(command + ["-t"], check=True)
        process = subprocess.Popen(command + ["-g", "daemon off;"],
                                   stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
        context = ssl.create_default_context(cafile=str(certificate))

        def request(host, path, method="GET", headers=None, body=None):
            connection = http.client.HTTPSConnection(host, tls, context=context, timeout=5)
            connection._create_connection = lambda _, timeout, source_address: socket.create_connection(
                ("127.0.0.1", tls), timeout, source_address)
            try:
                connection.request(method, path, body=body, headers=headers or {})
                response = connection.getresponse()
                return response.status, dict(response.getheaders()), response.read()
            finally:
                connection.close()

        try:
            for _ in range(50):
                if process.poll() is not None:
                    raise AssertionError(process.communicate())
                try:
                    with socket.create_connection(("127.0.0.1", tls), timeout=.2):
                        break
                except OSError:
                    time.sleep(.1)
            else:
                raise AssertionError("Nginx did not start")

            spoofed = {"X-Forwarded-For": "203.0.113.1", "X-Forwarded-Host": "evil.invalid",
                       "X-Forwarded-Proto": "http", "X-Forwarded-Port": "81",
                       "Forwarded": "for=203.0.113.1", "X-Original-URL": "/admin",
                       "Authorization": "Bearer ci-fixture"}
            status, headers, body = request(API, "/api/v1/maps?query=a%20b", headers=spoofed)
            assert status == 200 and headers["Strict-Transport-Security"] == "max-age=31536000"
            receipt = json.loads(body)
            assert receipt["path"] == "/api/v1/maps?query=a%20b"
            assert receipt["upstream"] == api_port and receipt["host"] == API
            assert receipt["forwardedFor"] == "127.0.0.1"
            assert receipt["forwardedHost"] == API and receipt["forwardedProto"] == "https"
            assert receipt["forwardedPort"] == "443" and receipt["forwarded"] is None
            assert receipt["rewrite"] is None and receipt["authorization"] == "Bearer ci-fixture"
            assert json.loads(request(API, "/api/v1/map-publications/fixture", "PUT",
                                      body=b"payload")[2])["body"] == "payload"
            for p in ("/health/live", "/health/ready"):
                assert request(API, p)[0] == 200
            for p in ("/", "/admin", "/metrics", "/health/internal", "/realms/locus/account/"):
                assert request(API, p)[0] == 404

            for p in ("/realms/locus/.well-known/openid-configuration",
                      "/realms/locus/protocol/openid-connect/auth?redirect_uri=http%3A%2F%2F127.0.0.1",
                      "/realms/locus/login-actions/reset-credentials",
                      "/realms/locus/account", "/realms/locus/account/",
                      "/resources/theme.css"):
                status, _, body = request(IDENTITY, p)
                assert status == 200 and json.loads(body)["upstream"] == identity_port, p
            for p in ("/admin", "/admin/", "/admin/realms", "/realms/master/account/",
                      "/realms/other/protocol/openid-connect/token", "/metrics", "/health/ready"):
                assert request(IDENTITY, p)[0] == 404, p
            for p in ("/realms/locus/../../admin/realms",
                      "/realms/locus/%2e%2e/%2e%2e/admin/realms",
                      "/realms/locus/protocol/openid-connect/%252e%252e",
                      "/realms//locus/account"):
                assert request(IDENTITY, p)[0] in (400, 404), p
            assert request(API, "/api/v1/maps", headers={"Host": IDENTITY})[0] == 421
            assert request(API, "/api/v1/map-publications/fixture", "PUT",
                           headers={"Content-Length": str(320*1024*1024+1)})[0] == 413
            assert request(IDENTITY, "/realms/locus/protocol/openid-connect/token", "PUT",
                           headers={"Content-Length": str(1024*1024+1)})[0] == 413

            connection = http.client.HTTPConnection("127.0.0.1", plain, timeout=5)
            connection.request("GET", "/api/v1/maps?query=fixture", headers={"Host": API})
            response = connection.getresponse()
            assert response.status == 308
            assert response.getheader("Location") == API_ORIGIN + "/api/v1/maps?query=fixture"
            response.read()
            connection.close()
        finally:
            process.terminate()
            try:
                _, errors = process.communicate(timeout=10)
            except subprocess.TimeoutExpired:
                process.kill()
                _, errors = process.communicate(timeout=5)
            if process.returncode not in (0, -15):
                raise AssertionError(errors)
        logs = access_log.read_text(encoding="utf-8")
        assert "ci-fixture" not in logs and "redirect_uri" not in logs and "query=" not in logs
        assert API in logs and IDENTITY in logs


verify()
print("Real Nginx TLS edge, canonical routes, body limits and forwarding isolation passed.")
