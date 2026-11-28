"""Exercise the real JWT bearer handler against a disposable TLS discovery issuer.
The signing keys and issuer exist only in this test; no production auth bypass.
"""
import base64
from contextlib import contextmanager
import http.server
import http.client
import hashlib
import uuid
import json
import os
from pathlib import Path
import ssl
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request

dll = Path(sys.argv[1]).resolve()
root = Path(sys.argv[2]).resolve()
issuer = "https://127.0.0.1:5443"
base = "http://127.0.0.1:5080"
audience = "https://api.locus.test"
key = root / "signing.key"
other = root / "other.key"

def openssl(*args, data=None):
    return subprocess.run(["openssl", *map(str, args)], input=data,
                          capture_output=True, check=True, timeout=15).stdout

def b64(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")

for path in (key, other):
    openssl("genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:2048", "-out", path)
modulus = openssl("rsa", "-in", key, "-noout", "-modulus").decode().strip().split("=", 1)[1]
jwks = {"keys": [{"kty": "RSA", "kid": "fixture", "use": "sig", "alg": "RS256",
                  "n": b64(bytes.fromhex(modulus)), "e": "AQAB"}]}
metadata = {"issuer": issuer, "jwks_uri": issuer + "/jwks",
            "authorization_endpoint": issuer + "/authorize", "token_endpoint": issuer + "/token",
            "id_token_signing_alg_values_supported": ["RS256"],
            "response_types_supported": ["code"], "subject_types_supported": ["public"]}

class Discovery(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        value = {"/.well-known/openid-configuration": metadata, "/jwks": jwks}.get(self.path)
        if value is None:
            self.send_error(404)
            return
        data = json.dumps(value).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

def token(subject="alpha", typ="at+jwt", signing=key, **claims):
    now = int(time.time())
    payload = dict(iss=issuer, aud=audience, sub=subject, scope="locus.player",
                   iat=now, nbf=now-1, exp=now+300, client_id="fixture", jti="fixture")
    payload.update(claims)
    encoded = ".".join(b64(json.dumps(x, separators=(",", ":")).encode()) for x in
                       ({"alg": "RS256", "kid": "fixture", "typ": typ}, payload))
    return encoded + "." + b64(openssl("dgst", "-sha256", "-sign", signing, data=encoded.encode()))

def sql(statement):
    subprocess.run(["psql", "-X", "-q", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1",
                    "-U", "locus", "-d", "locus", "-c", statement], check=True, timeout=15)

def request(path="/api/v1/me", bearer=None, expected=200, method="GET", data=None, headers=None):
    req = urllib.request.Request(base + path, method=method, data=data, headers=headers or {})
    if bearer is not None:
        req.add_header("Authorization", "Bearer " + bearer)
    try:
        response = urllib.request.urlopen(req, timeout=15)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        assert response.code == expected, (path, response.code, expected, response.read())
        if path == "/api/v1/me" or path.startswith("/api/v1/map-publications/"):
            assert response.headers.get("Cache-Control") == "no-store"
        if expected == 401:
            assert response.headers.get("WWW-Authenticate", "").startswith("Bearer")
        if expected == 202:
            assert response.headers["Location"] == path
        return json.load(response) if expected in (200, 202) else None

def publication_tests(env, valid):
    work = Path(sys.argv[3]).resolve()
    stage, inputs = work / "stage", work / "queue-input"
    store = work / "objects"
    good = (work / "prepared.locuspack").read_bytes()
    good_hash = hashlib.sha256(good).hexdigest()
    beta_token = token("beta")
    def route():
        return "/api/v1/map-publications/" + str(uuid.uuid4())
    def upload(path, data, bearer=valid, expected=202, digest=None, extra=None):
        headers = {"Content-Type": "application/octet-stream",
                   "X-Content-SHA256": digest or hashlib.sha256(data).hexdigest()}
        headers.update(extra or {})
        return request(path, bearer, expected, "PUT", data, headers)
    def run_job():
        p = subprocess.run(["dotnet", str(dll), "publication-queue", "run-one", str(stage), str(inputs)],
                           env=env, capture_output=True, text=True, timeout=500)
        assert p.returncode == 0, (p.stdout, p.stderr)
        return json.loads(p.stdout)

    path = route()
    upload(path, good, bearer=None, expected=401)
    upload(path, good, bearer=token("disabled"), expected=403)
    request(path, valid, 404)
    upload(path, good, expected=415, extra={"Content-Type": "application/json"})
    upload(path, good, expected=415, extra={"Content-Encoding": "gzip"})
    upload(path, good, expected=400, digest="not-a-digest")
    request(path, valid, 404)

    # A wrong hash cannot make a durable object or an executable job.
    mismatch = route()
    wrong = hashlib.sha256(b"not the transmitted bytes").hexdigest()
    upload(mismatch, good, expected=400, digest=wrong)
    assert request(mismatch, valid)["state"] == "failed"
    assert not (store / wrong[:2] / wrong).exists()
    upload(mismatch, good, expected=200, digest=wrong)
    upload(mismatch, good, expected=409)

    # Hold a real request open after sending one byte. Admission must be
    # visible before body completion, and another upload by this account
    # must be denied without disturbing the first reservation.
    stream = http.client.HTTPConnection("127.0.0.1", 5080, timeout=20)
    try:
        stream.putrequest("PUT", path)
        stream.putheader("Authorization", "Bearer " + token(player_id=beta))
        stream.putheader("Content-Type", "application/octet-stream")
        stream.putheader("Content-Length", str(len(good)))
        stream.putheader("X-Content-SHA256", good_hash)
        stream.endheaders()
        stream.send(good[:1])
        for _ in range(40):
            try:
                with urllib.request.urlopen(urllib.request.Request(base + path,
                    headers={"Authorization": "Bearer " + valid}), timeout=5) as response:
                    assert json.load(response)["state"] == "uploading"
                    break
            except urllib.error.HTTPError as error:
                assert error.code == 404
                time.sleep(.05)
        else:
            raise AssertionError("Upload reservation was not visible")
        upload(route(), good, expected=429)
        request(path, beta_token, 404)
        stream.send(good[1:])
        with stream.getresponse() as response:
            assert response.status == 202, (response.status, response.read())
            assert response.getheader("Location") == path
            queued = json.load(response)
    finally:
        stream.close()
    assert queued["state"] == "queued" and queued["archiveSha256"] == good_hash
    assert "ownerId" not in queued and queued["publicationId"] is None
    assert request(path, valid) == queued
    request(path, beta_token, 404)
    assert upload(path, good) == queued
    upload(path, b"different content", expected=409)
    second_path = route()
    second = upload(second_path, b"not a valid package")
    upload(route(), good, expected=429)

    result = run_job()
    assert result["id"] == queued["id"] and result["ownerId"] == alpha
    done = request(path, valid)
    assert done["state"] == "succeeded" and done["publicationId"] == result["publicationId"]
    assert upload(path, good, expected=200) == done
    request(path, beta_token, 404)
    result = run_job()
    assert result["id"] == second["id"] and result["state"] == "rejected"
    assert request(second_path, valid)["state"] == "rejected"
    assert run_job()["state"] == "idle"
    assert not list(stage.iterdir()) and not list(inputs.iterdir())

    # Terminal ingress jobs still count against the retained-job quota.
    # Three already exist; five failed reservations exhaust the account.
    for _ in range(5):
        upload(route(), b"wrong content", expected=400, digest=wrong)
    upload(route(), good, expected=429)
    print("Authenticated publication ingress passed.")

@contextmanager
def running(env):
    with (root / "api.log").open("w+") as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", base], env=env,
                                   stdout=log, stderr=subprocess.STDOUT)
        try:
            for _ in range(80):
                if process.poll() is not None:
                    raise RuntimeError("API exited")
                try:
                    request("/health/live")
                    break
                except urllib.error.URLError:
                    time.sleep(.25)
            else:
                raise RuntimeError("API did not start")
            yield
        finally:
            process.terminate()
            try:
                process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
            log.seek(0)
            print(log.read())

alpha = "00000000-0000-0000-0000-000000000001"
beta = "00000000-0000-0000-0000-000000000002"
disabled = "00000000-0000-0000-0000-000000000003"
sql(f"""INSERT INTO player_identities(issuer,subject,player_id) VALUES
 ('{issuer}','alpha','{alpha}'), ('{issuer}','beta','{beta}'),
 ('{issuer}','disabled','{disabled}')""")

server = http.server.ThreadingHTTPServer(("127.0.0.1", 5443), Discovery)
tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
tls.load_cert_chain(root / "tls.crt", root / "tls.key")
server.socket = tls.wrap_socket(server.socket, server_side=True)
thread = threading.Thread(target=server.serve_forever, daemon=True)
thread.start()
try:
    env = dict(os.environ, Auth__Issuer=issuer, Auth__Audience=audience,
               Publication__HttpEnabled="true",
               LOCUS_OBJECT_ROOT=str(Path(sys.argv[3]).resolve() / "objects"))
    with running(env):
        request(expected=401)
        request(bearer="not-a-token", expected=401)
        valid = token()
        assert request(bearer=valid)["id"] == alpha
        assert request(bearer=token("beta"))["id"] == beta
        assert request(bearer=token(player_id=beta, email="beta@example.test"))["id"] == alpha
        for invalid in (token(signing=other), token(iss=issuer+"/other"),
                        token(aud=audience+"/"), token(typ="JWT"),
                        token(exp=int(time.time())-60),
                        token(nbf=int(time.time())+120)):
            request(bearer=invalid, expected=401)
        for forbidden in (token("unknown"), token("Alpha"), token("disabled"),
                          token(scope="locus.player.other"), token(scope=""), token(subject=""),
                          token(act={"sub": "other"})):
            request(bearer=forbidden, expected=403)
        sql(f"UPDATE players SET active=false WHERE id='{alpha}'")
        try:
            request(bearer=valid, expected=403)
        finally:
            sql(f"UPDATE players SET active=true WHERE id='{alpha}'")
        assert request(bearer=valid)["id"] == alpha
        publication_tests(env, valid)
        sql(f"DELETE FROM player_identities WHERE issuer='{issuer}' AND subject='alpha'")
        request(bearer=valid, expected=403)
        request("/api/v1/maps")
    env.pop("Auth__Issuer")
    env.pop("Auth__Audience")
    env.pop("Publication__HttpEnabled")
    with running(env):
        request(bearer=token("beta"), expected=401)
        request("/api/v1/maps")
finally:
    server.shutdown()
    server.server_close()
    thread.join(timeout=5)
print("Authentication and active-player authorization passed.")
