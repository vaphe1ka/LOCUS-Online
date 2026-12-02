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
import socket
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
import io
from read_load import report as read_load_report, percentile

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

def sql(statement, timeout=15):
    subprocess.run(["psql", "-X", "-q", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1",
                    "-U", "locus", "-d", "locus", "-c", statement], check=True, timeout=timeout)

def scalar(statement):
    return subprocess.check_output(
        ["psql", "-X", "-qAt", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1",
         "-U", "locus", "-d", "locus", "-c", statement], text=True, timeout=30).strip()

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
        if path == "/api/v1/me" or path.startswith(("/api/v1/map-publications/", "/api/v1/attempts/", "/api/v1/revisions/", "/api/v1/maps/downloadable", "/api/v1/maps/sets", "/api/v1/me/sets")):
            assert response.headers.get("Cache-Control") == "no-store"
        if expected == 401:
            assert response.headers.get("WWW-Authenticate", "").startswith("Bearer")
        if expected in (201, 202):
            assert response.headers["Location"] == urllib.parse.urlsplit(path).path.removesuffix("/replay")
        return json.load(response) if expected in (200, 201, 202) else None

def invitation_tests(env):
    # This isolated process enables only the signed-account invite path.
    def operator(*args, expected=0):
        proc=subprocess.run(["dotnet",str(dll),"invitations",*args],env=env,
                            capture_output=True,text=True,timeout=40)
        assert proc.returncode==expected,(proc.stdout,proc.stderr)
        return json.loads(proc.stdout) if expected==0 else None
    subject="ci-invite-"+uuid.uuid4().hex
    alias="ci-other-"+uuid.uuid4().hex
    name="Invite_"+uuid.uuid4().hex[:12]
    path="/api/v1/account/register"
    def join(bearer, expected=200, data=b'{"acceptInvite":true}'):
        return request(path,bearer,expected,"PUT",data,{"Content-Type":"application/json"})
    invite=operator("issue",subject,name)
    assert invite["state"]=="invited" and invite["expiresAt"]
    operator("issue","beta","AlreadyLinked",expected=1)
    operator("issue",alias,"Bad Name",expected=1)
    join(None,401)
    join(token(subject,scope=""),403)
    join(token(alias,email="test@example.test"),403)
    join(token(subject),400,b'{"acceptInvite":false}')
    join(token(subject),400,b'{"acceptInvite":true,"playerId":"forged"}')
    assert request("/api/v1/me",token(subject),403) is None
    # Revoke/reissue before first use, then race two actual HTTP requests.
    operator("revoke",subject)
    join(token(subject),403)
    operator("issue",subject,name)
    sql(f"UPDATE account_invitations SET issued_at=now()-interval '8 days',expires_at=now()-interval '1 day' WHERE subject='{subject}'")
    join(token(subject),403)
    operator("issue",subject,name)
    from concurrent.futures import ThreadPoolExecutor
    bearer=token(subject)
    with ThreadPoolExecutor(max_workers=2) as pool:
        a,b=list(pool.map(lambda _:join(bearer),range(2)))
    assert a==b and a["displayName"]==name
    player=a["id"]
    try:
        assert request("/api/v1/me",bearer)==a
        operator("issue",subject,"NewName",expected=1)
        operator("revoke",subject,expected=1)
        assert scalar(f"SELECT count(*) FROM players WHERE normalized_name='{name.lower()}'")=="1"
        sql(f"UPDATE players SET active=false WHERE id='{player}'")
        join(bearer,403)
        request("/api/v1/me",bearer,403)
        sql(f"UPDATE players SET active=true WHERE id='{player}'")
        assert join(bearer)==a
        sql(f"DELETE FROM player_identities WHERE player_id='{player}'")
        join(bearer,403)
        operator("issue",subject,"NewName",expected=1)
    finally:
        sql(f"DELETE FROM account_invitations WHERE subject='{subject}'; DELETE FROM player_identities WHERE player_id='{player}'; DELETE FROM players WHERE id='{player}'")
    print("Signed subject-bound invitations, expiry, races and suspension passed.")

def privacy_tests(env):
    from concurrent.futures import ThreadPoolExecutor
    path="/api/v1/account/privacy"
    bearer=token("beta")
    inactive=token("disabled")
    def submit(kind,version,expected=200,bearer=bearer,confirm=True):
        return request(path+"/"+kind,bearer,expected,"PUT",
            json.dumps(dict(expectedVersion=version,confirm=confirm)).encode(),{"Content-Type":"application/json"})
    def operator(*args,expected=0):
        proc=subprocess.run(["dotnet",str(dll),"privacy",*args],env=env,capture_output=True,text=True,timeout=40)
        assert proc.returncode==expected,(proc.stdout,proc.stderr)
        return json.loads(proc.stdout) if expected==0 else None
    request(path,expected=401)
    request(path,token("unknown"),403)
    request(path,token("beta",scope=""),403)
    assert request(path,inactive)=={"export":None,"deletion":None}
    assert request(path,bearer)=={"export":None,"deletion":None}
    submit("unknown",0,400)
    submit("export",0,400,confirm=False)
    submit("export",1,409)
    submit("export",0,403,token("unknown"))
    try:
        with ThreadPoolExecutor(max_workers=2) as pool:
            a,b=list(pool.map(lambda _:submit("export",0),range(2)))
        assert a==b and a["export"]["version"]==1 and a["export"]["state"]=="pending"
        assert a["deletion"] is None
        export=a["export"]["id"]
        assert request(path,inactive)=={"export":None,"deletion":None}
        delete=submit("deletion",0,bearer=inactive)["deletion"]
        assert delete["state"]=="pending" and request(path,bearer)["deletion"] is None
        items=operator("list")["items"]
        assert {export,delete["id"]}<={row["id"] for row in items}
        # Export is a separate, owner-scoped, bounded metadata snapshot,
        # not resolution or a publicly accessible file.
        export_dir=root/"privacy-export"
        export_dir.mkdir(mode=0o700)
        destination=export_dir/"review.json"
        receipt=operator("export",export,str(destination))
        raw=destination.read_bytes()
        assert receipt["sha256"]==hashlib.sha256(raw).hexdigest() and receipt["bytes"]==len(raw)
        assert destination.stat().st_mode & 0o777==0o600
        data=json.loads(raw)
        assert data["playerId"]==beta and data["requestId"]==export and data["formatVersion"]==1
        assert [p["id"] for p in data["players"]]==[beta]
        assert all(i["subject"]=="beta" for i in data["linkedIdentities"])
        assert all(p["id"]!=delete["id"] for p in data["privacyRequests"])
        assert data["privacyRequests"][-1]["state"]=="pending"
        assert "replay_key" not in raw.decode() and "package_key" not in raw.decode()
        operator("export",export,str(destination),expected=1)
        operator("export",delete["id"],str(export_dir/"wrong.json"),expected=1)
        assert destination.read_bytes()==raw and not (export_dir/"wrong.json").exists()
        destination.unlink();export_dir.rmdir()
        assert request(path,bearer)["export"]["state"]=="pending"
        assert operator("resolve",export,"fulfilled")["state"]=="fulfilled"
        operator("resolve",export,"declined",expected=1)
        submit("export",0,409)
        submit("export",1,429)
        sql(f"UPDATE privacy_requests SET created_at=now()-interval '2 days',resolved_at=now()-interval '25 hours' WHERE id='{export}'")
        renewed=submit("export",1)["export"]
        assert renewed["version"]==2 and renewed["id"]!=export
        assert request(path,bearer)["export"]==renewed
        assert operator("resolve",delete["id"],"declined")["state"]=="declined"
        assert request(path,inactive)["deletion"]["state"]=="declined"
        assert scalar(f"SELECT count(*) FROM players WHERE id IN ('{beta}','{disabled}')")=="2"
    finally:
        sql(f"DELETE FROM privacy_requests WHERE player_id IN ('{beta}','{disabled}')")
    print("Private data-subject request ownership, inactive access, races and resolution passed.")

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
        return request(path + "?base=none&rights=1", bearer, expected, "PUT", data, headers)
    def run_job():
        p = subprocess.run(["dotnet", str(dll), "publication-queue", "run-one", str(stage), str(inputs)],
                           env=env, capture_output=True, text=True, timeout=500)
        assert p.returncode == 0, (p.stdout, p.stderr)
        return json.loads(p.stdout)

    path = route()
    headers={"Content-Type":"application/octet-stream","X-Content-SHA256":good_hash}
    for query in ("?base=none","?base=none&rights=0","?base=none&rights=2","?base=none&rights=1&rights=1"):
        request(path+query,valid,400,"PUT",good,headers)
    request(path,valid,404)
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
    retry = request(mismatch, valid)
    assert retry["state"] == "retryable" and retry["uploadRuns"] == 1 and retry["rightsVersion"]==1
    assert not (store / wrong[:2] / wrong).exists()
    upload(mismatch, good, expected=409)
    upload(mismatch, good, expected=400, digest=wrong)
    assert request(mismatch, valid)["uploadRuns"] == 2
    upload(mismatch, good, expected=400, digest=wrong)
    assert request(mismatch, valid)["state"] == "failed"
    assert upload(mismatch, good, expected=200, digest=wrong)["uploadRuns"] == 3

    # Hold a real request open after sending one byte. Admission must be
    # visible before body completion, and another upload by this account
    # must be denied without disturbing the first reservation.
    stream = http.client.HTTPConnection("127.0.0.1", 5080, timeout=20)
    try:
        stream.putrequest("PUT", path + "?base=none&rights=1")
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
        # A live writer must prevent automatic reservation recovery.
        probe = subprocess.run(["dotnet", str(dll), "queues", "reconcile-ingress", str(stage), str(inputs)],
                               env=env, capture_output=True, text=True, timeout=30)
        assert probe.returncode == 0 and json.loads(probe.stdout)["busy"], (probe.stdout, probe.stderr)
        assert request(path, valid)["state"] == "uploading"
        request(path, beta_token, 404)
        # Drop the connection mid-body. The same request may resume only
        # after the original writer has concluded its reservation.
    finally:
        stream.close()
    for _ in range(100):
        interrupted = request(path, valid)
        if interrupted["state"] == "retryable":
            break
        assert interrupted["state"] == "uploading"
        time.sleep(.1)
    else:
        raise AssertionError("Interrupted publication did not become retryable")
    assert interrupted["uploadRuns"] == 1
    upload(path, b"different content", expected=409)
    queued = upload(path, good)
    assert queued["state"] == "queued" and queued["archiveSha256"] == good_hash and queued["uploadRuns"] == 2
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

    # Old successful receipts retain their package references but do not
    # consume a permanent raw admission slot. Recent UUIDs still count,
    # including success and terminal failures.
    sql(f"""
        INSERT INTO publication_jobs(id,owner_id,request_id,archive_sha256,archive_bytes,state,
            runs,publication_id,created_at,finished_at,http_ingress,upload_runs)
        SELECT md5('old-publish-job'||n)::uuid,'{alpha}',md5('old-publish-request'||n)::uuid,
            '{good_hash}',{len(good)},'succeeded',1,'{done["publicationId"]}',
            now()-interval '3 days',now()-interval '3 days',true,1
        FROM generate_series(1,9) n;
    """)
    try:
        # Three recent jobs already exist; five further reservations
        # exhaust the rolling daily account cap even with old history.
        for _ in range(5):
            upload(route(), b"wrong content", expected=400, digest=wrong)
        upload(route(), good, expected=429)
        assert upload(path, good, expected=200) == done
    finally:
        sql("DELETE FROM publication_jobs WHERE id IN (SELECT md5('old-publish-job'||n)::uuid FROM generate_series(1,9) n)")
    # The current identity is discoverable independently of the original job.
    library = "/api/v1/me/sets"
    request(library, expected=401)
    request(library, token("disabled"), 403)
    request(library + "?limit=0", valid, 400)
    request(library + "?limit=101", valid, 400)
    own = request(library + "?limit=1", valid)
    assert len(own["items"]) == 1 and own["next"] is None
    entry = own["items"][0]
    assert entry["publicationId"] == done["publicationId"]
    assert entry["authoringId"] and entry["title"]
    lookup = library + "?limit=1&authoringId=" + urllib.parse.quote(entry["authoringId"], safe="")
    assert request(lookup, valid) == own
    assert request(lookup, beta_token) == {"items": [], "next": None}
    assert request(library + "?authoringId=unknown", valid) == {"items": [], "next": None}
    request(lookup + "&after=" + entry["setId"], valid, 400)
    assert request(library + "?after=" + entry["setId"], valid) == {"items": [], "next": None}
    detail_route = library + "/" + entry["setId"]
    detail = request(detail_route, valid)
    assert {k: detail[k] for k in entry} == entry
    assert len(detail["difficulties"]) == 1
    chart = detail["difficulties"][0]
    assert len(chart["authoringId"]) == 32 and len(chart["gameplaySha256"]) == 64
    assert not chart["ranked"]
    assert request(library, beta_token) == {"items": [], "next": None}
    request(detail_route, beta_token, 404)
    request(detail_route, expected=401)
    request(library + "/" + str(uuid.uuid4()), valid, 404)
    request(library + "/10000000-0000-0000-0000-000000000001", valid, 404)
    # A foreign cursor cannot reveal the ordering of someone else's sets.
    assert request(library + "?after=10000000-0000-0000-0000-000000000001", beta_token) == {"items": [], "next": None}
    print("Authenticated publication ingress and owner library passed.")
    return done["publicationId"]

def delivery_tests(valid):
    work = Path(sys.argv[3]).resolve()
    owner = "00000000-0000-0000-0000-000000000011"
    ids = scalar(f"""SELECT r.id FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
        JOIN song_sets s ON s.id=d.set_id WHERE s.owner_id='{owner}' ORDER BY r.is_current""").splitlines()
    assert len(ids) == 2
    old, new = ids
    def route(revision):
        return "/api/v1/revisions/" + revision + "/package"
    def archive(path, bearer=valid, expected=200, extra=None):
        headers = dict(extra or {})
        if bearer is not None:
            headers["Authorization"] = "Bearer " + bearer
        req = urllib.request.Request(base + path + "/archive", headers=headers)
        try:
            response = urllib.request.urlopen(req, timeout=15)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            assert response.code == expected, (path, response.code, expected)
            assert response.headers.get("Cache-Control") == "no-store"
            if expected != 200:
                assert response.headers.get("X-Content-SHA256") is None
                return None
            data = response.read()
            assert response.headers["Content-Type"] == "application/octet-stream"
            assert int(response.headers["Content-Length"]) == len(data)
            assert response.headers["X-Content-SHA256"] == hashlib.sha256(data).hexdigest()
            assert response.headers["Content-Disposition"] == 'attachment; filename="map.locuspack"'
            return data

    catalog = "/api/v1/maps/downloadable"
    request(catalog, expected=401)
    request(catalog, token("disabled"), 403)
    request(catalog + "?limit=101", valid, 400)
    request(catalog + "?after=invalid", valid, 400)
    all_ids = [item["revisionId"] for item in request(catalog + "?limit=100", valid)["items"]]
    assert new in all_ids and old not in all_ids
    assert "30000000-0000-0000-0000-000000000001" not in all_ids
    paged = []
    path = catalog + "?limit=1"
    while True:
        page = request(path, valid)
        paged.extend(item["revisionId"] for item in page["items"])
        if page["next"] is None:
            break
        assert page["next"] == paged[-1] and len(paged) <= len(all_ids)
        path = catalog + "?limit=1&after=" + page["next"]
    assert paged == all_ids
    detail_id=request(catalog,valid)["items"][0]["setId"]
    detail=request("/api/v1/maps/sets/"+detail_id,valid)
    assert detail["setId"]==detail_id and detail["difficulties"] and detail["archiveBytes"]>0
    assert all(x["revisionId"] in all_ids for x in detail["difficulties"])
    authoring_ids=[x["authoringDifficultyId"] for x in detail["difficulties"]]
    assert len(set(authoring_ids))==len(authoring_ids)
    assert all(len(x)==32 and all(ch in "0123456789abcdef" for ch in x) for x in authoring_ids)
    request("/api/v1/maps/sets/"+detail_id,expected=401)
    request("/api/v1/maps/sets/"+str(uuid.uuid4()),valid,404)
    for query in ("status=invalid","sort=invalid","minStars=-1","minStars=5&maxStars=4","maxStars=NaN"):
        request(catalog+"?"+query,valid,400)
    assert request(catalog+"?q="+urllib.parse.quote("%_"),valid)["items"]==[]
    assert {x["revisionId"] for x in request(catalog+"?setId="+detail_id,valid)["items"]}=={x["revisionId"] for x in detail["difficulties"]}
    assert request(catalog+"?q="+urllib.parse.quote(detail["title"]),valid)["items"]
    assert detail["mapper"]=="Mapper" and detail["tags"]==["tech","stream"]
    assert request(catalog+"?q=mapper",valid)["items"]
    assert request(catalog+"?q=stream",valid)["items"]
    thumb="/api/v1/maps/sets/"+detail_id+"/thumbnail/"+detail["publicationId"]
    assert len(detail["thumbnailSha256"])==64
    def thumbnail(path,expected=200,bearer=valid):
        headers={} if bearer is None else {"Authorization":"Bearer "+bearer}
        req=urllib.request.Request(base+path,headers=headers)
        try:
            response=urllib.request.urlopen(req,timeout=15)
        except urllib.error.HTTPError as error:
            response=error
        with response:
            assert response.code==expected,(response.code,expected)
            assert response.headers["Cache-Control"]=="no-store"
            if expected==200:
                assert response.headers["Content-Type"]=="application/octet-stream"
                pixels=response.read()
                assert len(pixels)==192*108*3
                assert hashlib.sha256(pixels).hexdigest()==detail["thumbnailSha256"]
                return pixels
    thumbnail(thumb)
    thumbnail(thumb,401,None)
    thumbnail("/api/v1/maps/sets/"+str(uuid.uuid4())+"/thumbnail/"+detail["publicationId"],404)
    thumbnail("/api/v1/maps/sets/"+detail_id+"/thumbnail/"+str(uuid.uuid4()),404)
    thumb_blob=work/"objects"/detail["thumbnailSha256"][:2]/detail["thumbnailSha256"]
    original=thumb_blob.read_bytes()
    try:
        thumb_blob.chmod(0o600)
        thumb_blob.write_bytes(bytes([original[0]^1])+original[1:])
        thumb_blob.chmod(0o400)
        thumbnail(thumb,503)
    finally:
        thumb_blob.chmod(0o600)
        thumb_blob.write_bytes(original)
        thumb_blob.chmod(0o400)
    sql(f"UPDATE song_sets SET visibility='held' WHERE id='{detail_id}'")
    try:
        thumbnail(thumb,404)
        request("/api/v1/maps/sets/"+detail_id,valid,404)
    finally:
        sql(f"UPDATE song_sets SET visibility='published' WHERE id='{detail_id}'")
    assert thumbnail(thumb)==original
    sql(f"UPDATE revisions SET is_current=false,ranked=false,publication='withdrawn' WHERE id='{new}'")
    try:
        assert new not in [item["revisionId"] for item in request(catalog, valid)["items"]]
        request(route(new), valid, 404)
    finally:
        sql(f"UPDATE revisions SET publication='published',is_current=true WHERE id='{new}'")
    request(route(old), expected=401)
    archive(route(old), bearer=None, expected=401)
    request(route(old), token("disabled"), 403)
    request(route(str(uuid.uuid4())), valid, 404)
    request(route("30000000-0000-0000-0000-000000000001"), valid, 404)
    archive(route("30000000-0000-0000-0000-000000000001"), expected=404)
    previous = None
    for rev, name in [(old, "prepared.locuspack"), (new, "publication-v2.locuspack")]:
        path = route(rev)
        descriptor = request(path, valid)
        data = (work / name).read_bytes()
        assert descriptor["revisionId"] == rev and descriptor["archiveBytes"] == len(data)
        assert descriptor["archiveSha256"] == hashlib.sha256(data).hexdigest()
        assert descriptor["authoringDifficultyId"] == "a"*32
        assert descriptor["audioDurationMs"] == 3000 and descriptor["difficultyVersion"] == 7
        assert len(descriptor["gameplaySha256"]) == 64
        assert archive(path, token("beta")) == data
        if previous:
            assert previous["difficultyId"] == descriptor["difficultyId"]
            assert previous["publicationId"] != descriptor["publicationId"]
            assert previous["archiveSha256"] != descriptor["archiveSha256"]
        previous = descriptor
    archive(route(old), extra={"Range": "bytes=0-9"}, expected=400)

    # Withdrawal is checked by revision, not by knowledge of the digest.
    sql(f"UPDATE revisions SET publication='withdrawn' WHERE id='{old}'")
    try:
        request(route(old), valid, 404)
        archive(route(old), expected=404)
        assert archive(route(new)) == (work / "publication-v2.locuspack").read_bytes()
    finally:
        sql(f"UPDATE revisions SET publication='published' WHERE id='{old}'")

    # Missing or corrupted storage must fail before binary headers or bytes.
    digest = previous["archiveSha256"]
    stored = work / "objects" / digest[:2] / digest
    backup = work / "delivery-backup"
    stored.rename(backup)
    try:
        archive(route(new), expected=503)
        data = backup.read_bytes()
        stored.write_bytes(bytes([data[0] ^ 1]) + data[1:])
        stored.chmod(0o400)
        archive(route(new), expected=503)
    finally:
        stored.unlink(missing_ok=True)
        backup.rename(stored)
    assert archive(route(new)) == (work / "publication-v2.locuspack").read_bytes()
    print("Authenticated immutable map delivery passed.")

def attempt_tests(valid, publication):
    work = Path(sys.argv[3]).resolve()
    store = work / "objects"
    revision = subprocess.check_output(
        ["psql", "-X", "-qAt", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1", "-U", "locus",
         "-d", "locus", "-c", f"SELECT id FROM revisions WHERE package_publication_id='{publication}' AND is_current"],
        text=True, timeout=15).strip()
    assert uuid.UUID(revision)
    beta_token = token("beta")
    def route():
        return "/api/v1/attempts/" + str(uuid.uuid4())
    def issue(path, bearer=valid, expected=201, **fields):
        data = dict(revisionId=revision, ratePercent=100, modFlags=0)
        data.update(fields)
        return request(path, bearer, expected, "PUT", json.dumps(data).encode(),
                       {"Content-Type": "application/json"})
    def replay(path, data, bearer=valid, expected=202, digest=None):
        return request(path + "/replay", bearer, expected, "PUT", data,
                       {"Content-Type": "application/octet-stream",
                        "X-Content-SHA256": digest or hashlib.sha256(data).hexdigest()})

    path = route()
    issue(path, bearer=None, expected=401)
    issue(path, bearer=token("disabled"), expected=403)
    issue(path, expected=400, playerId=beta)
    issue(path, expected=400, modSeed=1)
    issue(path, expected=400, pp=999999)
    issue(path, expected=400, ratePercent=49)
    issue(path, expected=400, modFlags=64)
    issue(path, expected=400, modFlags=3)
    issue(path, expected=400, modFlags=512)
    issue(path, expected=404, revisionId="30000000-0000-0000-0000-000000000001")
    issue(path, expected=404, revisionId=str(uuid.uuid4()))
    request(path, valid, 404)
    issue(path, expected=201)
    attempt = request(path, valid)
    assert attempt["state"] == "issued" and attempt["revisionId"] == revision
    assert attempt["audioDurationMs"] == 3000 and len(attempt["gameplaySha256"]) == 64
    assert attempt["modSeed"] == 0 and attempt["judgementVersion"] == 1
    assert attempt["difficultyVersion"] == 7 and attempt["performanceVersion"] == 4
    assert attempt["replaySha256"] is None and attempt["replayBytes"] is None
    assert "ownerId" not in attempt and "playerId" not in attempt
    assert issue(path, expected=200) == attempt
    issue(path, expected=409, ratePercent=125)
    request(path, beta_token, 404)
    other_attempt = issue(path, bearer=beta_token)
    assert other_attempt["id"] != attempt["id"]

    random_path = route()
    random_attempt = issue(random_path, modFlags=32, ratePercent=125)
    assert 0 <= random_attempt["modSeed"] <= 4294967295
    assert issue(random_path, expected=200, modFlags=32, ratePercent=125) == random_attempt
    issue(random_path, expected=409, modFlags=16, ratePercent=125)
    expired_path = route()
    expired = issue(expired_path)
    sql(f"""UPDATE attempts SET issued_at=now()-interval '3 hours',
         expires_at=now()-interval '1 hour' WHERE id='{expired["id"]}'""")
    assert request(expired_path, valid)["state"] == "expired"
    replay(expired_path, b"replay", expected=409)

    data = (work / "valid.replay").read_bytes()
    digest = hashlib.sha256(data).hexdigest()
    # More than the old lifetime count and byte limits of verified replay
    # metadata must not prevent a new attempt or a replay reservation.
    # Disposable rows only; no fake replay is delivered or reverified.
    sql(f"""
        INSERT INTO attempts(id,player_id,revision_id,idempotency_key,rate_percent,mod_flags,mod_seed,
            judgement_version,replay_key,replay_sha256,received_at,state,issued_at,expires_at,
            difficulty_version,performance_version,replay_bytes,upload_runs,verification_runs)
        SELECT md5('old-quota-attempt'||n)::uuid,'{alpha}','{revision}',md5('old-quota-request'||n)::uuid,
            100,0,0,1,'sha256/'||repeat('f',64),repeat('f',64),now()-interval '3 days','verified',
            now()-interval '4 days',now()-interval '2 days',7,4,4194304,1,1
        FROM generate_series(1,40) n;
        INSERT INTO verified_scores(attempt_id,perfect,good,bad,miss,max_combo,
            accuracy_percent,difficulty_version,performance_version,pp)
        SELECT md5('old-quota-attempt'||n)::uuid,3,0,0,0,3,100,7,4,1
        FROM generate_series(1,40) n;
    """)
    quota_path = route()
    try:
        new_quota = issue(quota_path)
        assert new_quota["state"] == "issued"
        replay(quota_path, data, expected=400, digest=hashlib.sha256(uuid.uuid4().bytes).hexdigest())
        assert request(quota_path,valid)["state"] == "retryable"
        assert scalar("SELECT count(*) FROM attempts WHERE id IN (SELECT md5('old-quota-attempt'||n)::uuid FROM generate_series(1,40) n) AND state='verified'") == "40"
    finally:
        sql(f"""
            DELETE FROM verified_scores WHERE attempt_id IN
                (SELECT md5('old-quota-attempt'||n)::uuid FROM generate_series(1,40) n);
            DELETE FROM attempts WHERE id IN
                (SELECT md5('old-quota-attempt'||n)::uuid FROM generate_series(1,40) n)
                OR (player_id='{alpha}' AND idempotency_key='{quota_path.rsplit("/",1)[1]}');
        """)
    replay(route(), data, expected=404)
    replay(path, data, bearer=token("disabled"), expected=403)
    bad_path = route()
    bad = issue(bad_path)
    wrong = hashlib.sha256(b"wrong replay").hexdigest()
    replay(bad_path, data, expected=400, digest=wrong)
    reserved = request(bad_path, valid)
    assert reserved["state"] == "retryable" and reserved["replaySha256"] == wrong
    assert reserved["replayBytes"] == len(data)
    assert not (store / wrong[:2] / wrong).exists()
    replay(bad_path, data, expected=409)  # Cannot replace the frozen digest.
    replay(bad_path, data[:-1], expected=409, digest=wrong)
    replay(bad_path, data, expected=400, digest=wrong)
    assert request(bad_path, valid)["state"] == "retryable"
    replay(bad_path, data, expected=400, digest=wrong)
    assert request(bad_path, valid)["state"] == "failed"
    assert replay(bad_path, data, expected=200, digest=wrong)["state"] == "failed"
    assert not (store / wrong[:2] / wrong).exists()

    # Hold replay admission open; another replay for the same player
    # must be denied before it writes a second body.
    stream = http.client.HTTPConnection("127.0.0.1", 5080, timeout=20)
    try:
        stream.putrequest("PUT", path + "/replay")
        stream.putheader("Authorization", "Bearer " + valid)
        stream.putheader("Content-Type", "application/octet-stream")
        stream.putheader("Content-Length", str(len(data)))
        stream.putheader("X-Content-SHA256", digest)
        stream.endheaders()
        stream.send(data[:1])
        for _ in range(40):
            if request(path, valid)["state"] == "uploading":
                break
            time.sleep(.05)
        else:
            raise AssertionError("Replay reservation was not visible")
        replay(random_path, data, expected=429)
        stream.send(data[1:])
        with stream.getresponse() as response:
            assert response.status == 202, (response.status, response.read())
            assert response.getheader("Location") == path
            queued = json.load(response)
    finally:
        stream.close()
    assert queued["id"] == attempt["id"] and queued["state"] == "queued"
    assert queued["replaySha256"] == digest and queued["replayBytes"] == len(data)
    assert (store / digest[:2] / digest).read_bytes() == data
    assert request(path, valid) == queued
    assert replay(path, data) == queued
    replay(path, b"other replay", expected=409)
    assert request(path, beta_token)["id"] == other_attempt["id"]
    replay(path, data, bearer=None, expected=401)

    # The publication and replay endpoints share one upload slot per
    # account, even though each has its own retained storage budget.
    cross = http.client.HTTPConnection("127.0.0.1", 5080, timeout=20)
    map_path = "/api/v1/map-publications/" + str(uuid.uuid4())
    try:
        cross.putrequest("PUT", path + "/replay")
        cross.putheader("Authorization", "Bearer " + beta_token)
        cross.putheader("Content-Type", "application/octet-stream")
        cross.putheader("Content-Length", str(len(data)))
        cross.putheader("X-Content-SHA256", digest)
        cross.endheaders()
        cross.send(data[:1])
        for _ in range(40):
            if request(path, beta_token)["state"] == "uploading":
                break
            time.sleep(.05)
        else:
            raise AssertionError("Second account replay reservation was not visible")
        request(map_path + "?base=none&rights=1", beta_token, 429, "PUT", b"map",
                {"Content-Type": "application/octet-stream",
                 "X-Content-SHA256": hashlib.sha256(b"map").hexdigest()})
        request(map_path, beta_token, 404)
        # Abort a real partial HTTP body while the reservation owns the slot.
        cross.close()
        for _ in range(100):
            interrupted = request(path, beta_token)
            if interrupted["state"] == "retryable":
                break
            time.sleep(.05)
        else:
            raise AssertionError("Interrupted upload was not released for retry")
        assert interrupted["id"] == other_attempt["id"]
        assert interrupted["replaySha256"] == digest and interrupted["replayBytes"] == len(data)
        replay(path, b"wrong", bearer=beta_token, expected=409)
        retry = replay(path, data, bearer=beta_token)
        assert retry["state"] == "queued" and retry["id"] == other_attempt["id"]
        assert replay(path, data, bearer=beta_token) == retry
    finally:
        cross.close()

    # Unverified replay data must not create a score or leaderboard entry.
    result = subprocess.check_output(
        ["psql", "-X", "-qAt", "-h", "127.0.0.1", "-U", "locus", "-d", "locus",
         "-c", f"SELECT count(*) FROM verified_scores WHERE attempt_id='{attempt["id"]}'"],
        text=True, timeout=15).strip()
    assert result == "0"
    # Four active attempts per player, excluding expired/failed attempts.
    unused = route()
    issue(unused)
    another = route()
    issue(another)
    issue(route(), expected=429)
    def abandon(target, bearer=valid, expected=200, body=None):
        if body is None:
            body=json.dumps(dict(revisionId=revision,ratePercent=100,modFlags=0)).encode()
        return request(target+"/abandon",bearer,expected,"PUT",body,{"Content-Type":"application/json"})
    abandon(unused,None,401)
    abandon(unused,beta_token,204)
    request(unused,beta_token,404)
    assert request(unused,valid)["state"]=="issued"
    abandon(unused,valid,400,b'{"state":"abandoned"}')
    abandon(unused,valid,409,json.dumps(dict(revisionId=revision,ratePercent=125,modFlags=0)).encode())
    early=route()
    abandon(early,expected=204)
    abandon(early,expected=204)
    issue(early,expected=409)
    request(early,valid,404)
    # Opaque preemptive cancellation reveals nothing about a hidden or
    # nonexistent revision; a mismatched retry cannot reuse the UUID.
    opaque=route()
    absent=json.dumps(dict(revisionId=str(uuid.uuid4()),ratePercent=100,modFlags=0)).encode()
    abandon(opaque,expected=204,body=absent)
    abandon(opaque,expected=409)
    abandon(path,valid,409) # an accepted replay may never be cancelled
    abandoned=abandon(unused)
    assert abandoned["state"]=="abandoned" and abandoned["replaySha256"] is None
    assert abandon(unused)==abandoned and issue(unused,expected=200)==abandoned
    replay(unused,data,expected=409)
    # Repeated abandoned attempts release the active and retained slots,
    # while exact UUID tombstones still prevent issuance.
    for _ in range(35):
        temporary=route()
        issue(temporary)
        assert abandon(temporary)["state"]=="abandoned"
    issue(route())
    print("Server attempt, abandonment and replay admission passed.")
    return path, random_path, revision

def verification_tests(env, valid, path, random_path, revision):
    work = Path(sys.argv[3]).resolve()
    stage, inputs = work / "stage", work / "queue-input"
    beta_token = token("beta")
    first = request(path, valid)
    second = request(path, beta_token)
    def scalar(statement):
        return subprocess.check_output(
            ["psql", "-X", "-qAt", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1",
             "-U", "locus", "-d", "locus", "-c", statement], text=True, timeout=30).strip()
    measured_replays = []
    def command(*args, expected=0):
        proc = subprocess.run(["dotnet", str(dll), *map(str, args)], env=env,
                              capture_output=True, text=True, timeout=500)
        assert proc.returncode == expected, (args, proc.returncode, proc.stdout, proc.stderr)
        if expected:
            assert not proc.stdout
            return None
        result=json.loads(proc.stdout)
        if args[:2]==("replay-queue","run-one") and result["state"]!="idle":
            events=[]
            for line in proc.stderr.splitlines():
                try:
                    event=json.loads(line)
                except ValueError:
                    continue
                if event.get("eventName")=="jobCompleted":
                    events.append(event)
            assert len(events)==1
            e=events[0]
            assert e["kind"]=="replay" and e["jobId"]==result["attemptId"] and e["state"]==result["state"]
            assert e["executionMs"]>=0 and e["queueWaitMs"] is not None and e["queueWaitMs"]>=0
            if result["state"]=="verified":
                measured_replays.append(e)
        return result
    def run(expected=0):
        return command("replay-queue", "run-one", stage, inputs, expected=expected)
    def recover(attempt, expected=0):
        return command("replay-queue", "recover", attempt["id"], stage, inputs, "--reconciled", expected=expected)

    history = "/api/v1/attempts/history"
    request(history, None, 401)
    request(history, token("disabled"), 403)
    request(history + "?limit=0", valid, 400)
    request(history + "?limit=101", valid, 400)
    assert request(history, valid) == {"items": [], "next": None}
    request(path + "/score", valid, 404)
    request(path + "/score", None, 401)
    # A publication scheduler crash must block the replay scheduler too.
    # Use a real previously admitted terminal job as a trusted test fixture.
    job = scalar("SELECT id FROM publication_jobs WHERE state='failed' AND runs=3 LIMIT 1")
    assert uuid.UUID(job)
    sql(f"UPDATE publication_jobs SET state='running',finished_at=NULL WHERE id='{job}'")
    try:
        run(expected=1)
        assert request(path, valid)["state"] == "queued"
    finally:
        sql(f"UPDATE publication_jobs SET state='failed',finished_at=now() WHERE id='{job}'")

    # Fail the score transaction after C++ has evaluated the real replay.
    # No partial score or verified state may survive. The persistent slot
    # must block both queues even though no worker container remains.
    sql("""CREATE FUNCTION ci_reject_score() RETURNS trigger LANGUAGE plpgsql AS $score$
    BEGIN RAISE EXCEPTION 'injected score failure'; END; $score$;
    CREATE TRIGGER ci_reject_score BEFORE UPDATE ON attempts
    FOR EACH ROW WHEN (NEW.state='verified') EXECUTE FUNCTION ci_reject_score()""")
    try:
        run(expected=1)
        assert request(path, valid)["state"] == "running"
        request(path + "/score", valid, 404)
        assert scalar(f"SELECT count(*) FROM verified_scores WHERE attempt_id='{first["id"]}'") == "0"
        assert not list(stage.iterdir()) and not list(inputs.iterdir())
        run(expected=1)
        command("publication-queue", "run-one", stage, inputs, expected=1)
        marker = inputs / "leftover"
        marker.write_bytes(b"operator must reconcile")
        try:
            recover(first, expected=1)
        finally:
            marker.unlink()
    finally:
        sql("DROP TRIGGER ci_reject_score ON attempts; DROP FUNCTION ci_reject_score()")
    assert recover(first)["state"] == "queued"

    # Historical published revisions are still valid for issued attempts.
    command("ranking","revision",revision,"rank")
    sql(f"UPDATE revisions SET is_current=false WHERE id='{revision}'")
    try:
        result = run()
        assert result == {"attemptId": first["id"], "state": "verified"}
        verified = request(path, valid)
        assert verified["state"] == "verified"
        score = request(path + "/score", valid)
        golden = json.loads((work / "score.json").read_text())
        assert score["attemptId"] == first["id"]
        assert score["perfect"] == 3 and score["accuracyPercent"] == 100
        assert score["maxCombo"] == 3 and score["timedHits"] == 3
        assert score["histogram"] == golden["histogram"]
        assert not score["rankApproved"] and score["pp"] >= 0
        assert score["difficultyVersion"] == 7 and score["performanceVersion"] == 4
        assert scalar(f"SELECT verification_runs FROM attempts WHERE id='{first["id"]}'") == "2"
        board_path=f"/api/v1/revisions/{revision}/leaderboard"
        assert request(board_path)["items"] == []
        command("ranking","score",second["id"],"approve",expected=1)
        before_rank=request("/api/v1/rankings/players")
        sql("""CREATE FUNCTION ci_fail_rank_stamp() RETURNS trigger LANGUAGE plpgsql AS $fail$
        BEGIN RAISE EXCEPTION 'injected rank refresh failure'; END; $fail$;
        CREATE TRIGGER ci_fail_rank_stamp BEFORE UPDATE ON global_ranking_snapshot
        FOR EACH ROW EXECUTE FUNCTION ci_fail_rank_stamp()""")
        try:
            command("ranking","score",first["id"],"approve",expected=1)
            assert not request(path+"/score",valid)["rankApproved"]
            assert request(board_path)["items"]==[]
            assert request("/api/v1/rankings/players")==before_rank
        finally:
            sql("DROP TRIGGER ci_fail_rank_stamp ON global_ranking_snapshot; DROP FUNCTION ci_fail_rank_stamp()")
        command("ranking","score",first["id"],"approve")
        assert request(path+"/score",valid)["rankApproved"]
        assert request(board_path)["items"][0]["attemptId"]==first["id"]
        assert scalar("SELECT count(*) FROM ((SELECT * FROM global_ranking_v1 EXCEPT SELECT * FROM global_ranking_computed_v1) UNION ALL (SELECT * FROM global_ranking_computed_v1 EXCEPT SELECT * FROM global_ranking_v1)) diff")=="0"
        assert request(f"/api/v1/players/{alpha}/profile")["rankedRevisions"]>=1
        # Approval of a visible but obsolete competition is historical only.
        assert request("/api/v1/rankings/players")["items"]==before_rank["items"]
        assert all(x["attemptId"]!=first["id"] for x in request(f"/api/v1/players/{alpha}/profile")["items"])
        command("ranking","revision",revision,"unrank")
        unranked=request(board_path)
        assert not unranked["ranked"] and unranked["items"][0]["attemptId"]==first["id"]
        command("ranking","score",first["id"],"approve",expected=1)
        command("ranking","revision",revision,"rank")
        command("ranking","score",first["id"],"revoke")
        assert not request(path+"/score",valid)["rankApproved"]
        assert request(board_path)["items"]==[]
        request(path + "/score", beta_token, 404)
        page = request(history, valid)
        assert page["next"] is None and len(page["items"]) == 1
        entry = page["items"][0]
        assert entry["attemptId"] == first["id"] and entry["requestId"] == verified["requestId"]
        assert entry["revisionId"] == revision and entry["pp"] == score["pp"]
        assert entry["accuracyPercent"] == score["accuracyPercent"] and not entry["rankApproved"]
        assert request(history, beta_token) == {"items": [], "next": None}

        # Disable the second account before execution: it is rejected
        # without a score, despite having submitted mathematically valid bytes.
        sql(f"UPDATE players SET active=false WHERE id='{beta}'")
        try:
            assert run() == {"attemptId": second["id"], "state": "rejected"}
        finally:
            sql(f"UPDATE players SET active=true WHERE id='{beta}'")
        request(path + "/score", beta_token, 404)
    finally:
        command("ranking","revision",revision,"unrank")
        sql(f"UPDATE revisions SET is_current=true WHERE id='{revision}'")

    # A replay with wrong offset/settings is rejected by the C++ verifier.
    data = (work / "offset.replay").read_bytes()
    headers = {"Content-Type": "application/octet-stream",
               "X-Content-SHA256": hashlib.sha256(data).hexdigest()}
    queued = request(random_path + "/replay", valid, 202, "PUT", data, headers)
    assert run() == {"attemptId": queued["id"], "state": "rejected"}
    request(random_path + "/score", valid, 404)
    assert request(random_path, valid)["state"] == "rejected"
    assert run()["state"] == "idle"
    assert not list(stage.iterdir()) and not list(inputs.iterdir())
    assert scalar(f"SELECT count(*) FROM verified_scores WHERE attempt_id='{first["id"]}'") == "1"
    # Two more real scores, including one for another owner.
    data = (work / "valid.replay").read_bytes()
    headers = {"Content-Type": "application/octet-stream",
               "X-Content-SHA256": hashlib.sha256(data).hexdigest()}
    # The private opt-in publishes verified map scores; global PP requires rank approval.
    # Test the same real replay on ranked and unranked revisions.
    prior_auto=env.get("LOCUS_PRIVATE_AUTO_RANK")
    env["LOCUS_PRIVATE_AUTO_RANK"]="1"
    try:
        for bearer in (valid, beta_token):
            ranked=bearer==valid
            command("ranking","revision",revision,"rank" if ranked else "unrank")
            new_path = "/api/v1/attempts/" + str(uuid.uuid4())
            request(new_path, bearer, 201, "PUT",
                    json.dumps(dict(revisionId=revision, ratePercent=100, modFlags=0)).encode(),
                    {"Content-Type": "application/json"})
            accepted = request(new_path + "/replay", bearer, 202, "PUT", data, headers)
            assert run() == {"attemptId": accepted["id"], "state": "verified"}
            assert request(new_path+"/score",bearer)["rankApproved"]==ranked
            if ranked:
                assert request(f"/api/v1/revisions/{revision}/leaderboard")["items"][0]["attemptId"]==accepted["id"]
                # The older identical score stays revoked.
                assert not request(path+"/score",valid)["rankApproved"]
                command("ranking","score",accepted["id"],"revoke")
            else:
                board=request(f"/api/v1/revisions/{revision}/leaderboard")
                assert not board["ranked"] and board["items"][0]["attemptId"]==accepted["id"]
                assert not board["items"][0]["rankApproved"]
                before=request("/api/v1/rankings/players")["items"]
                command("ranking","score",accepted["id"],"revoke")
                assert request(f"/api/v1/revisions/{revision}/leaderboard")["items"]==[]
                command("ranking","score",accepted["id"],"publish")
                assert request(f"/api/v1/revisions/{revision}/leaderboard")["items"][0]["attemptId"]==accepted["id"]
                assert request("/api/v1/rankings/players")["items"]==before
    finally:
        if prior_auto is None:
            env.pop("LOCUS_PRIVATE_AUTO_RANK",None)
        else:
            env["LOCUS_PRIVATE_AUTO_RANK"]=prior_auto
        command("ranking","revision",revision,"unrank")
    all_scores = request(history, valid)["items"]
    foreign = request(history, beta_token)["items"]
    assert len(all_scores) == 2 and len(foreign) == 1
    assert all_scores[0]["pp"] == all_scores[1]["pp"]
    assert [x["attemptId"] for x in all_scores] == sorted(x["attemptId"] for x in all_scores)
    first_page = request(history + "?limit=1", valid)
    assert first_page["items"] == all_scores[:1] and first_page["next"] == all_scores[0]["attemptId"]
    assert request(history + "?limit=1&after=" + first_page["next"], valid) == {
        "items": all_scores[1:], "next": None}
    assert request(history + "?after=" + foreign[0]["attemptId"], valid) == {"items": [], "next": None}
    assert request(history + "?after=" + all_scores[0]["attemptId"], beta_token) == {"items": [], "next": None}
    # Board-only results can appear in public history, revoked/private results cannot.
    # A can read B's published replay, but not a revoked or private score.
    score_path="/api/v1/scores/"+foreign[0]["attemptId"]
    detail=request(score_path,valid)
    assert detail["attemptId"]==foreign[0]["attemptId"] and detail["playerId"]==beta
    assert detail["revisionId"]==foreign[0]["revisionId"] and detail["ratePercent"]==foreign[0]["ratePercent"]
    assert detail["replaySha256"]==hashlib.sha256(data).hexdigest() and detail["replayBytes"]==len(data)
    assert detail["maxCombo"]==foreign[0]["maxCombo"] and not detail["rankApproved"]
    request(score_path,None,401)
    request(score_path,token("disabled"),403)
    request(score_path+"/replay",None,401)
    for old in all_scores:
        request("/api/v1/scores/"+old["attemptId"],valid,404)
        request("/api/v1/scores/"+old["attemptId"]+"/replay",valid,404)
    def replay_download():
        req=urllib.request.Request(base+score_path+"/replay",headers={"Authorization":"Bearer "+valid})
        with urllib.request.urlopen(req,timeout=15) as response:
            assert response.headers["Cache-Control"]=="no-store"
            assert response.headers["Content-Type"]=="application/octet-stream"
            assert int(response.headers["Content-Length"])==len(data)
            assert response.headers["X-Content-SHA256"]==detail["replaySha256"]
            assert response.read()==data
    replay_download()
    request(score_path+"/replay",valid,400,headers={"Range":"bytes=0-1"})
    command("ranking","score",foreign[0]["attemptId"],"revoke")
    request(score_path,valid,404)
    request(score_path+"/replay",valid,404)
    command("ranking","score",foreign[0]["attemptId"],"publish")
    replay_download()
    public_beta=request(f"/api/v1/players/{beta}/profile?history=true")
    assert public_beta["history"] and public_beta["next"] is None
    assert [x["attemptId"] for x in public_beta["items"]]==[foreign[0]["attemptId"]]
    public_alpha=request(f"/api/v1/players/{alpha}/profile?history=true")
    assert not any(x["attemptId"] in {v["attemptId"] for v in all_scores} for x in public_alpha["items"])
    assert request(f"/api/v1/players/{beta}/profile?history=true&after="+all_scores[0]["attemptId"])["items"]==[]
    request(f"/api/v1/players/{beta}/profile?after="+foreign[0]["attemptId"],expected=400)
    # Recalculate actual retained bytes using the isolated production worker.
    generation=command("recalculate-scores","start")["generationId"]
    command("recalculate-scores","activate",generation,expected=1)
    original=request(score_path,valid)
    first_calc=command("recalculate-scores","run-one",generation,stage,inputs)
    assert first_calc["state"]=="computed"
    assert command("recalculate-scores","status",generation)["computed"]==1
    # Independent invocations resume at an uncomputed attempt.
    for _ in range(32):
        item=command("recalculate-scores","run-one",generation,stage,inputs)
        if item["state"]=="complete": break
    else: raise AssertionError("recalculation did not finish")
    status=command("recalculate-scores","status",generation)
    assert status["computed"]>=3 and status["remaining"]==0 and status["maxPpDelta"]<1e-8
    assert request(score_path,valid)==original
    command("recalculate-scores","activate",generation)
    assert request(score_path,valid)==original
    assert scalar("SELECT count(*) FROM ((SELECT * FROM global_ranking_v1 EXCEPT SELECT * FROM global_ranking_computed_v1) UNION ALL (SELECT * FROM global_ranking_computed_v1 EXCEPT SELECT * FROM global_ranking_v1)) diff")=="0"
    command("ranking","score",foreign[0]["attemptId"],"revoke")
    request(score_path,valid,404)
    command("recalculate-scores","activate","original")
    request(score_path,valid,404)
    command("recalculate-scores","activate",generation)
    request(score_path,valid,404)
    command("recalculate-scores","activate","original")
    command("recalculate-scores","discard",generation)
    command("ranking","score",foreign[0]["attemptId"],"publish")
    # Role grants and revocations are checked against the live account, not JWT claims.
    moderation="/api/v1/moderation"
    def put_decision(target, body, bearer=valid, expected=200):
        return request(moderation+target,bearer,expected,"PUT",json.dumps(body).encode(),
                       {"Content-Type":"application/json"})
    def grant(owner,role,enabled,expected_enabled,bearer=valid,expected=200):
        return put_decision(f"/players/{owner}/capability/{role}",
            {"enabled":enabled,"expectedEnabled":expected_enabled,"reason":"Integration test"},
            bearer,expected)
    target="/ranking/score/"+all_scores[0]["attemptId"]
    decision={"operation":"publish","expectedState":"private","reason":"Independent replay review"}
    request(moderation+"/capabilities",None,401)
    assert request(moderation+"/capabilities",valid)=={"items":[]}
    request(moderation+"/audit",valid,403)
    put_decision(target,decision,valid,403)
    put_decision(target,decision,token("alpha",roles=["administrator","ranking-reviewer"]),403)
    grant(beta,"ranking-reviewer",True,False,expected=403)
    command("moderation","grant",alpha,"administrator","CI bootstrap")
    assert request(moderation+"/capabilities",valid)=={"items":["administrator"]}
    grant(beta,"ranking-reviewer",True,False)
    assert request(moderation+"/capabilities",beta_token)=={"items":["ranking-reviewer"]}
    put_decision(target,decision,valid,403)
    review_path=f"/api/v1/revisions/{revision}/competition"
    initial=request(review_path,valid)
    assert initial["status"]=="unranked"
    def review(action,state,bearer,expected=200):
        return request(review_path,bearer,expected,"PUT",json.dumps(
            {"operation":action,"expectedVersion":state["version"],"reason":"Review workflow test"}).encode(),
            {"Content-Type":"application/json"})
    request(moderation+"/reviews",valid,403)
    review("submit",initial,beta_token,403)
    review("rank",initial,beta_token,409)
    pending=review("submit",initial,valid)
    assert pending["status"]=="pending" and pending["version"]==initial["version"]+1
    assert any(x["revisionId"]==revision for x in request(moderation+"/reviews",beta_token)["items"])
    review("qualify",initial,beta_token,409)
    qualified=review("qualify",pending,beta_token)
    assert qualified["status"]=="qualified"
    put_decision("/ranking/revision/"+revision,{"operation":"rank","expectedState":"unranked","reason":"Bypass"},beta_token,400)
    ranked=review("rank",qualified,beta_token)
    assert ranked["status"]=="ranked" and request(board_path)["ranked"]
    unranked=review("unrank",ranked,beta_token)
    assert unranked["status"]=="unranked" and not request(board_path)["ranked"]
    pending=review("submit",unranked,valid)
    loved=review("love",pending,beta_token)
    assert loved["status"]=="loved" and not request(board_path)["ranked"]
    assert request(board_path)["items"]
    review("unrank",loved,beta_token)
    own="/ranking/score/"+foreign[0]["attemptId"]
    put_decision(own,{"operation":"publish","expectedState":"public","reason":"Self review"},beta_token,403)
    assert put_decision(target,decision,beta_token)["state"]=="public"
    put_decision(target,decision,beta_token,409)
    revoke={"operation":"revoke","expectedState":"public","reason":"Review withdrawn"}
    assert put_decision(target,revoke,beta_token)["state"]=="private"
    logs=request(moderation+"/audit?limit=2",valid)
    assert len(logs["items"])==2 and logs["next"]==logs["items"][-1]["id"]
    assert logs["items"][0]["actorId"]==beta and logs["items"][0]["reason"]=="Review withdrawn"
    assert logs["items"][0]["previousState"]=="public" and logs["items"][0]["nextState"]=="private"
    assert request(moderation+"/audit?limit=2&before="+str(logs["next"]),valid)["items"][0]["id"]<logs["next"]
    # Reports are idempotent and private; independent moderator resolves a case.
    command("moderation","grant",alpha,"moderator","CI reports")
    report_id=str(uuid.uuid4())
    report_path="/api/v1/reports/"+report_id
    body={"target":"player","targetId":beta,"reason":"Account concern"}
    def report(route,fields,bearer=beta_token,expected=201):
        return request(route,bearer,expected,"PUT",json.dumps(fields).encode(),{"Content-Type":"application/json"})
    request(report_path,beta_token,404)
    report(report_path,body,None,401)
    case=report(report_path,body)
    assert case["state"]=="open" and case["version"]==0 and case["reporterId"]==beta
    assert report(report_path,body,expected=200)==case
    assert request("/api/v1/reports",beta_token)["items"]==[case]
    assert request("/api/v1/reports",valid)["items"]==[]
    assert request("/api/v1/reports?after="+report_id,beta_token)["items"]==[]
    report(report_path,dict(body,reason="Different"),expected=409)
    report("/api/v1/reports/"+str(uuid.uuid4()),body,expected=409)
    request(report_path,valid,404)
    request(moderation+"/reports",beta_token,403)
    assert any(x["id"]==case["id"] for x in request(moderation+"/reports",valid)["items"])
    case_route=moderation+"/reports/"+case["id"]
    def resolve(operation,version,bearer=valid,expected=200):
        return report(case_route,{"operation":operation,"expectedVersion":version,"reason":"Case decision"},bearer,expected)
    resolve("dismiss",0,beta_token,403)
    dismissed=resolve("dismiss",0)
    assert dismissed["state"]=="dismissed"
    resolve("resolve",0,expected=409)
    appeal=report(report_path+"/appeal",{"expectedVersion":1,"reason":"Additional review requested"},expected=200)
    assert appeal["state"]=="appealed" and appeal["version"]==2
    resolve("resolve",2)
    report(report_path+"/appeal",{"expectedVersion":3,"reason":"Again"},expected=409)
    # Private score evidence is visible only to authorized reviewers.
    evidence=moderation+"/score-evidence/"+all_scores[0]["attemptId"]
    request(evidence,None,401)
    item=request(evidence,beta_token)
    assert item["attemptId"]==all_scores[0]["attemptId"] and not item["boardApproved"]
    assert item["replaySha256"] and "riskFlags" in item
    assert any(x["attemptId"]==item["attemptId"] for x in request(moderation+"/score-evidence",beta_token)["items"])
    command("moderation","revoke",alpha,"moderator","CI reports cleanup")
    grant(beta,"ranking-reviewer",False,True)
    request(evidence,beta_token,403)
    request(moderation+"/audit",beta_token,403)
    put_decision(target,decision,beta_token,403)
    assert request(moderation+"/capabilities",beta_token)=={"items":[]}
    command("moderation","revoke",alpha,"administrator","CI cleanup")
    print("Transactional replay verification, generation recalculation and moderation authorization passed.")
    assert measured_replays
    execution=[e["executionMs"] for e in measured_replays]
    queue=[e["queueWaitMs"] for e in measured_replays]
    metrics={"samples":len(execution),"chart":"existing short integration fixture",
             "executionP50Ms":percentile(execution,.5),"executionP95Ms":percentile(execution,.95),
             "queueWaitP95Ms":percentile(queue,.95),"targetExecutionP95Ms":10000,
             "withinTarget":percentile(execution,.95)<=10000}
    print("W11 replay integration timing: "+json.dumps(metrics))
    (root/"replay-timing.json").write_text(json.dumps(metrics,indent=2),encoding="utf-8")


def converted_product(env, fixture):
    work = Path(sys.argv[3]).resolve()
    worker_env = dict(env)
    if "LOCUS_TEST_SCHEDULER_CONNECTION" in env:
        worker_env.update(ConnectionStrings__Locus=env["LOCUS_TEST_SCHEDULER_CONNECTION"],
                          Deployment__SeparatedDatabaseRoles="true")
    def run(queue):
        result = subprocess.run(["dotnet", str(dll), queue, "run-one",
                                 str(work / "stage"), str(work / "queue-input")],
                                env=worker_env, capture_output=True, text=True, timeout=500)
        assert result.returncode == 0, (queue, result.stdout, result.stderr)
        return json.loads(result.stdout)
    def headers(data):
        return {"Content-Type": "application/octet-stream",
                "X-Content-SHA256": hashlib.sha256(data).hexdigest()}

    archive = (fixture / "export.locuspack").read_bytes()
    replay = (fixture / "client.replay").read_bytes()
    expected = int((fixture / "client-perfect.txt").read_text())
    def provision(name):
        subject = "product-" + uuid.uuid4().hex
        result = subprocess.run(["dotnet", str(dll), "provision-player", subject, name],
                                env=env, capture_output=True, text=True, timeout=40)
        assert result.returncode == 0, (result.stdout, result.stderr)
        bearer = token(subject)
        assert request(bearer=bearer)["id"] == result.stdout.strip()
        return bearer
    publisher = provision("Product_Publisher")
    player = provision("Product_Player")
    publication = "/api/v1/map-publications/" + str(uuid.uuid4())
    request(publication + "?base=none&rights=1", publisher, 202, "PUT", archive, headers(archive))
    completed = run("publication-queue")
    assert completed["state"] == "succeeded", completed
    record = request(publication, publisher)
    assert record["state"] == "succeeded"
    entries = request("/api/v1/maps/downloadable?q=LOCUS%20Migration%20Test", player)["items"]
    revision = next(item["revisionId"] for item in entries if item["title"] == "LOCUS Migration Test")
    download = urllib.request.Request(base + f"/api/v1/revisions/{revision}/package/archive",
                                      headers={"Authorization": "Bearer " + player})
    with urllib.request.urlopen(download, timeout=30) as reply:
        assert reply.read() == archive

    attempt = "/api/v1/attempts/" + str(uuid.uuid4())
    settings = json.dumps(dict(revisionId=revision, ratePercent=100, modFlags=0)).encode()
    receipt = request(attempt, player, 201, "PUT", settings, {"Content-Type": "application/json"})
    assert receipt["modSeed"] == 0
    request(attempt + "/replay", player, 202, "PUT", replay, headers(replay))
    assert run("replay-queue") == {"attemptId": receipt["id"], "state": "verified"}
    server_score = request(attempt + "/score", player)
    assert server_score["perfect"] == expected and server_score["accuracyPercent"] == 100
    print("Converted pack published, downloaded by a second player and verified against the game score.")


def publication_updates(env, valid):
    # All real publication updates and replay verification use the separated
    # worker login. Ranking/recalculation CLI retain trusted fixture login.
    worker_env=dict(env)
    if "LOCUS_TEST_SCHEDULER_CONNECTION" in env:
        worker_env.update(ConnectionStrings__Locus=env["LOCUS_TEST_SCHEDULER_CONNECTION"],
                          Deployment__SeparatedDatabaseRoles="true")
    work = Path(sys.argv[3]).resolve()
    good = (work / "prepared.locuspack").read_bytes()
    changed = (work / "publication-v2.locuspack").read_bytes()
    bearer = token("beta")
    library = "/api/v1/me/sets"
    alpha_entry = request(library, valid)["items"][0]
    def path():
        return "/api/v1/map-publications/" + str(uuid.uuid4())
    def put(route, data, target=None, expected=202):
        query = "?base=none&rights=1" if target is None else "?base=" + target["publicationId"] + "&set=" + target["setId"] + "&rights=1"
        return request(route+query, bearer, expected, "PUT", data, {
            "Content-Type": "application/octet-stream", "X-Content-SHA256": hashlib.sha256(data).hexdigest()})
    def run():
        result = subprocess.run(["dotnet", str(dll), "publication-queue", "run-one",
                                 str(work/"stage"), str(work/"queue-input")],
                                env=worker_env, capture_output=True, text=True, timeout=500)
        assert result.returncode == 0, (result.stdout, result.stderr)
        return json.loads(result.stdout)
    wrong = path()
    put(wrong, good, alpha_entry)
    assert run()["failureCode"] == "base_conflict"
    assert request(wrong, bearer)["state"] == "rejected"
    assert request(library, bearer)["items"] == []
    first = path()
    queued = put(first, good)
    assert queued["hasPrecondition"] and queued["expectedSetId"] is None and queued["rightsVersion"]==1
    assert run()["state"] == "succeeded"
    original = request(first, bearer)
    entry = request(library, bearer)["items"][0]
    assert entry["setId"] != alpha_entry["setId"]
    assert entry["publicationId"] == original["publicationId"]
    chart = request(library+"/"+entry["setId"], bearer)["difficulties"][0]
    old_revision, competition = chart["revisionId"], chart["competitionId"]
    before_ranking = request("/api/v1/rankings/players")["items"]
    def command(*args):
        result = subprocess.run(["dotnet", str(dll), *map(str,args)],env=worker_env if args[0]=="replay-queue" else env,
                                capture_output=True,text=True,timeout=500)
        assert result.returncode==0,(args,result.stdout,result.stderr)
        return json.loads(result.stdout)
    def issue(revision):
        route="/api/v1/attempts/"+str(uuid.uuid4())
        receipt=request(route,bearer,201,"PUT",json.dumps(dict(revisionId=revision,ratePercent=100,modFlags=0)).encode(),
                        {"Content-Type":"application/json"})
        return route,receipt
    def verify(route, receipt):
        data=(work/"valid.replay").read_bytes()
        request(route+"/replay",bearer,202,"PUT",data,{"Content-Type":"application/octet-stream",
            "X-Content-SHA256":hashlib.sha256(data).hexdigest()})
        assert command("replay-queue","run-one",work/"stage",work/"queue-input")=={
            "attemptId":receipt["id"],"state":"verified"}
        command("ranking","score",receipt["id"],"approve")
    command("ranking","revision",old_revision,"rank")
    attempt,receipt=issue(old_revision)
    verify(attempt,receipt)
    old_board=request(f"/api/v1/revisions/{old_revision}/leaderboard")["items"]
    assert old_board[0]["attemptId"]==receipt["id"]
    ranked=request("/api/v1/rankings/players")["items"]
    assert ranked!=before_ranking
    fresh, stale = path(), path()
    put(fresh, changed, entry)
    put(stale, good, entry)
    # UUID binds the base as well as digest; it cannot be rewritten.
    put(fresh, changed, expected=409)
    done = run()
    assert done["state"] == "succeeded" and done["publicationId"] != entry["publicationId"]
    assert run()["failureCode"] == "base_conflict"
    assert request(stale, bearer)["state"] == "rejected"
    updated = request(library, bearer)["items"][0]
    assert updated["publicationId"] == done["publicationId"] and updated["setId"] == entry["setId"]
    assert put(first, good, expected=200) == original
    assert put(fresh, changed, entry, 200) == request(fresh, bearer)
    assert request(library, bearer)["items"] == [updated]
    assert request(library, valid)["items"] == [alpha_entry]
    metadata_chart=request(library+"/"+entry["setId"],bearer)["difficulties"][0]
    metadata_revision=metadata_chart["revisionId"]
    assert metadata_revision!=old_revision and metadata_chart["competitionId"]==competition
    assert metadata_chart["ranked"] and metadata_chart["difficultyId"]==chart["difficultyId"]
    assert request(f"/api/v1/revisions/{metadata_revision}/leaderboard")["items"]==old_board
    assert request("/api/v1/rankings/players")["items"]==ranked
    # Rank moderation applies to all package members of the competition.
    command("ranking","revision",metadata_revision,"unrank")
    unranked=request(f"/api/v1/revisions/{old_revision}/leaderboard")
    assert not unranked["ranked"] and unranked["items"]==old_board
    command("ranking","revision",metadata_revision,"rank")
    assert request(f"/api/v1/revisions/{old_revision}/leaderboard")["items"]==old_board
    # An already issued attempt remains bound to its old immutable package.
    historical, historical_receipt=issue(metadata_revision)
    class Utf8ZipInfo(zipfile.ZipInfo):
        def _encodeFilenameFlags(self):
            return self.filename.encode("utf-8"), self.flag_bits | 0x800
    with zipfile.ZipFile(io.BytesIO(changed)) as archive:
        data={name:archive.read(name) for name in archive.namelist()}
    chart_name=next(name for name in data if name.endswith(".json") and name!="set.locus.json")
    changed_chart=json.loads(data[chart_name])
    changed_chart["turns"][0]["timeMs"]+=125
    data[chart_name]=json.dumps(changed_chart).encode()
    def pack(files):
        output=io.BytesIO()
        with zipfile.ZipFile(output,"w",compression=zipfile.ZIP_STORED) as archive:
            for name,content in files.items():
                archive.writestr(Utf8ZipInfo(name),content)
        return output.getvalue()
    next_job=path()
    put(next_job,pack(data),updated)
    assert run()["state"]=="succeeded"
    gameplay_chart=request(library+"/"+entry["setId"],bearer)["difficulties"][0]
    assert gameplay_chart["difficultyId"]==chart["difficultyId"]
    assert gameplay_chart["competitionId"]!=competition and not gameplay_chart["ranked"]
    unranked=request(f"/api/v1/revisions/{gameplay_chart['revisionId']}/leaderboard")
    assert not unranked["ranked"] and unranked["items"]==[]
    assert request("/api/v1/rankings/players")["items"]==before_ranking
    verify(historical,historical_receipt)
    assert request("/api/v1/rankings/players")["items"]==before_ranking
    assert request(historical+"/score",bearer)["rankApproved"]
    # Full snapshot update: rename the original difficulty and add another.
    gameplay_entry=request(library,bearer)["items"][0]
    renamed=dict(changed_chart,title="Renamed difficulty")
    second=dict(renamed,difficultyId="bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",title="Second difficulty")
    multi=dict(data)
    del multi[chart_name]
    multi["renamed.json"]=json.dumps(renamed).encode()
    multi["second.json"]=json.dumps(second).encode()
    put(path(),pack(multi),gameplay_entry)
    assert run()["state"]=="succeeded"
    detail=request(library+"/"+entry["setId"],bearer)["difficulties"]
    assert len(detail)==2
    kept=next(d for d in detail if d["difficultyId"]==chart["difficultyId"])
    added=next(d for d in detail if d["difficultyId"]!=chart["difficultyId"])
    assert kept["competitionId"]==gameplay_chart["competitionId"]
    assert kept["revisionId"]!=gameplay_chart["revisionId"] and not added["ranked"]
    catalog="/api/v1/maps/downloadable?limit=100"
    ids={d["revisionId"] for d in request(catalog,bearer)["items"]}
    assert {kept["revisionId"],added["revisionId"]}<=ids
    # Deliberately restore historical bytes using the current base. A new
    # publication and competition must not resurrect old ranked scores.
    multi_entry=request(library,bearer)["items"][0]
    revert=path()
    put(revert,good,multi_entry)
    reverted=run()
    assert reverted["state"]=="succeeded" and reverted["publicationId"]!=original["publicationId"]
    current=request(library+"/"+entry["setId"],bearer)["difficulties"]
    assert len(current)==1 and current[0]["difficultyId"]==chart["difficultyId"]
    assert current[0]["competitionId"] not in (competition,kept["competitionId"])
    assert not current[0]["ranked"]
    ids={d["revisionId"] for d in request(catalog,bearer)["items"]}
    assert current[0]["revisionId"] in ids and added["revisionId"] not in ids
    for rid in (added["revisionId"],kept["revisionId"]):
        request(f"/api/v1/revisions/{rid}/package",valid,404)
        request(f"/api/v1/revisions/{rid}/package/archive",valid,404)
    assert scalar(f"SELECT count(*) FROM difficulty_removal_audit WHERE difficulty_id='{added['difficultyId']}'")== "1"
    request("/api/v1/attempts/"+str(uuid.uuid4()),bearer,404,"PUT",
            json.dumps(dict(revisionId=added["revisionId"],ratePercent=100,modFlags=0)).encode(),
            {"Content-Type":"application/json"})
    assert request("/api/v1/rankings/players")["items"]==before_ranking
    assert put(first,good,expected=200)==original
    assert put(revert,good,multi_entry,200)==request(revert,bearer)
    print("Owner-checked preconditions, immutable replay, competition and full snapshot lifecycle passed.")
    # W7.4: withdraw the whole set, including all historical direct-ID delivery.
    target=request(library,bearer)["items"][0]
    revision=current[0]["revisionId"]
    command("ranking","revision",revision,"rank")
    scored_path,scored_attempt=issue(revision)
    verify(scored_path,scored_attempt)
    assert request("/api/v1/rankings/players")["items"]!=before_ranking
    queued_path,queued_attempt=issue(revision)
    replay=(work/"valid.replay").read_bytes()
    headers={"Content-Type":"application/octet-stream","X-Content-SHA256":hashlib.sha256(replay).hexdigest()}
    request(queued_path+"/replay",bearer,202,"PUT",replay,headers)
    unused,_=issue(revision)
    stale_update=path()
    put(stale_update,changed,target)
    route=library+"/"+target["setId"]+"/visibility"
    def visibility(state,epoch,bearer=bearer,expected=200,publication=target["publicationId"]):
        body=json.dumps(dict(publicationId=publication,visibilityVersion=epoch,visibility=state)).encode()
        return request(route,bearer,expected,"PUT",body,{"Content-Type":"application/json"})
    visibility("withdrawn",0,valid,404)
    visibility("withdrawn",0,None,401)
    visibility("withdrawn",0,expected=409,publication=str(uuid.uuid4()))
    visibility("held",0,expected=400)
    hidden=visibility("withdrawn",0)
    assert hidden["visibilityVersion"]==1 and visibility("withdrawn",0)==hidden
    assert request(library,bearer)["items"][0]["visibility"]=="withdrawn"
    assert request(library+"/"+target["setId"],bearer)["difficulties"][0]["revisionId"]==revision
    assert not any(d["setId"]==target["setId"] for d in request(catalog,bearer)["items"])
    assert request("/api/v1/rankings/players")["items"]==before_ranking
    for rid in (revision,old_revision,metadata_revision):
        request(f"/api/v1/revisions/{rid}/package",valid,404)
        request(f"/api/v1/revisions/{rid}/package/archive",valid,404)
        request(f"/api/v1/revisions/{rid}/leaderboard",expected=404)
    request("/api/v1/attempts/"+str(uuid.uuid4()),valid,404,"PUT",
        json.dumps(dict(revisionId=revision,ratePercent=100,modFlags=0)).encode(),{"Content-Type":"application/json"})
    request(unused+"/replay",bearer,409,"PUT",replay,headers)
    visibility("published",0,expected=409)
    # A real moderation hold overlays, rather than replaces, owner withdrawal.
    command("moderation","grant",alpha,"moderator","CI hold review")
    hold_route="/api/v1/moderation/sets/"+target["setId"]
    def decision(operation,epoch,actor=valid,expected=200,pub=target["publicationId"]):
        return request(hold_route,actor,expected,"PUT",json.dumps(dict(operation=operation,
            publicationId=pub,expectedVersion=epoch,reason="CI moderation decision")).encode(),
            {"Content-Type":"application/json"})
    request(hold_route,bearer,403)
    decision("hold",1,bearer,403)
    decision("hold",1,pub=str(uuid.uuid4()),expected=409)
    held=decision("hold",1)
    assert held["heldFrom"]=="withdrawn" and held["visibilityVersion"]==2
    assert request(hold_route,valid)==held
    assert any(x["setId"]==target["setId"] for x in request("/api/v1/moderation/sets/held",valid)["items"])
    visibility("published",2,expected=409)
    decision("release",1,expected=409)
    command("moderation","grant",beta,"moderator","CI owner conflict")
    decision("release",2,bearer,403)
    command("moderation","revoke",beta,"moderator","CI owner conflict cleanup")
    released=decision("release",2)
    assert released["visibility"]=="withdrawn" and released["heldFrom"] is None
    restored=visibility("published",3)
    assert restored["visibilityVersion"]==4
    assert request(library,bearer)["items"][0]["visibility"]=="published"
    assert not request(library+"/"+target["setId"],bearer)["difficulties"][0]["ranked"]
    assert request(f"/api/v1/revisions/{revision}/package",valid)["revisionId"]==revision
    assert request(unused,bearer)["state"]=="revoked"
    request(unused+"/replay",bearer,409,"PUT",replay,headers)
    assert run()["failureCode"]=="base_conflict"
    assert request(stale_update,bearer)["state"]=="rejected"
    assert command("replay-queue","run-one",work/"stage",work/"queue-input")=={
        "attemptId":queued_attempt["id"],"state":"rejected"}
    assert request(scored_path+"/score",bearer)["rankApproved"]
    assert request("/api/v1/rankings/players")["items"]==before_ranking
    # Hold a published/ranked set and prove the rank/attempt epoch stays revoked on release.
    command("ranking","revision",revision,"rank")
    held_unused,_=issue(revision)
    assert request("/api/v1/rankings/players")["items"]!=before_ranking
    held=decision("hold",4)
    assert held["heldFrom"]=="published" and held["visibilityVersion"]==5
    request(f"/api/v1/revisions/{revision}/package",valid,404)
    assert request("/api/v1/rankings/players")["items"]==before_ranking
    visibility("published",5,expected=409)
    released=decision("release",5)
    assert released["visibility"]=="published" and released["visibilityVersion"]==6
    assert not request(library+"/"+target["setId"],bearer)["difficulties"][0]["ranked"]
    assert request(held_unused,bearer)["state"]=="revoked"
    assert request("/api/v1/rankings/players")["items"]==before_ranking
    assert scalar(f"SELECT count(*) FROM set_visibility_audit WHERE set_id='{target['setId']}'")=="6"
    # Account epochs fence pre-ban issued attempts even after reinstatement.
    epoch_path,epoch_attempt=issue(revision)
    queued_epoch_path,queued_epoch_attempt=issue(revision)
    request(queued_epoch_path+"/replay",bearer,202,"PUT",replay,headers)
    account_route="/api/v1/moderation/accounts/"+beta
    account=request(account_route,valid)
    def account_decision(active,version,bearer=valid,expected=200):
        return request(account_route,bearer,expected,"PUT",json.dumps(dict(active=active,
            expectedVersion=version,reason="CI account review")).encode(),{"Content-Type":"application/json"})
    assert account["active"]
    account_decision(False,account["version"],bearer,403)
    suspended=account_decision(False,account["version"])
    assert not suspended["active"] and suspended["version"]==account["version"]+1
    request(bearer=bearer,expected=403)
    request(epoch_path,bearer,403)
    status=request("/api/v1/account/status",bearer)
    assert not status["active"] and status["reason"]=="CI account review"
    request("/api/v1/account/status",None,401)
    account_decision(True,account["version"],expected=409)
    account_decision(True,suspended["version"])
    assert request(bearer=bearer)["id"]==beta
    assert request(epoch_path,bearer)["state"]=="revoked"
    assert request(queued_epoch_path,bearer)["state"]=="rejected"
    assert scalar(f"SELECT count(*) FROM attempts WHERE player_id='{beta}' AND state IN ('queued','retryable')")=="0"
    request(epoch_path+"/replay",bearer,409,"PUT",replay,headers)
    assert request("/api/v1/account/status",bearer)["reason"] is None
    command("moderation","revoke",alpha,"moderator","CI hold cleanup")
    print("Set withdrawal, moderation hold, restore and stale attempt/publication invalidation passed.")

def large_ranking_load(valid, env):
    # Disposable synthetic metadata only; no fake replay or score enters
    # a real service. This runs inside the existing 10k catalog fixture.
    prefix = "ci-load-player-"
    player = scalar("SELECT md5('load-player'||1)::uuid")
    revision = scalar("SELECT md5('catalog-revision'||100)::uuid")
    def refresh():
        subprocess.run(["dotnet", str(dll), "refresh-ranking"], env=env,
                       check=True, timeout=150, capture_output=True)
    try:
        sql(f"""
            INSERT INTO players(id,display_name,normalized_name)
            SELECT md5('load-player'||n)::uuid,'Load player '||n,'{prefix}'||n
            FROM generate_series(1,1000) n;
            INSERT INTO attempts(id,player_id,revision_id,idempotency_key,rate_percent,mod_flags,mod_seed,
                judgement_version,replay_key,replay_sha256,received_at,state,issued_at,expires_at,
                difficulty_version,performance_version,replay_bytes,upload_runs,verification_runs)
            SELECT md5('load-attempt'||n)::uuid,md5('load-player'||((n-1)/100+1))::uuid,
                md5('catalog-revision'||(100+200*((n-1)%50)))::uuid,md5('load-request'||n)::uuid,
                100,0,0,1,'sha256/'||repeat('f',64),repeat('f',64),now(),'verified',
                now()-interval '1 minute',now()+interval '1 hour',7,4,100,1,1
            FROM generate_series(1,100000) n;
            INSERT INTO verified_scores(attempt_id,perfect,good,bad,miss,max_combo,
                accuracy_percent,difficulty_version,performance_version,pp,rank_approved,board_approved)
            SELECT md5('load-attempt'||n)::uuid,100,0,0,0,100,100,7,4,
                5+(n%200)/10.0,true,true
            FROM generate_series(1,100000) n;
            ANALYZE players; ANALYZE attempts; ANALYZE verified_scores;
        """, timeout=120)
        refresh()
        assert scalar(f"SELECT count(*) FROM attempts a JOIN players p ON p.id=a.player_id WHERE p.normalized_name LIKE '{prefix}%'") == "100000"
        assert scalar(f"SELECT count(*) FROM global_ranking_v1 g JOIN players p ON p.id=g.player_id WHERE p.normalized_name LIKE '{prefix}%'") == "1000"
        profile = request(f"/api/v1/players/{player}/profile")
        assert profile["rankedRevisions"] == 50 and len(profile["items"]) == 10
        assert profile["rank"] is not None and profile["totalPp"] > 0
        history = request(f"/api/v1/players/{player}/profile?history=true")
        assert len(history["items"]) == 10 and history["next"]
        board = f"/api/v1/revisions/{revision}/leaderboard?limit=50&playerId={player}"
        page = request(board)
        assert page["ranked"] and len(page["items"]) == 50 and page["ownRank"] is not None
        assert len({x["playerId"] for x in page["items"]}) == 50 and page["next"]
        endpoints = [
            ("catalog", "/api/v1/maps?limit=50", None),
            ("catalogSearch", "/api/v1/maps/downloadable?" + urllib.parse.urlencode(
                {"q":"фильтр-10k","sort":"stars-desc","limit":50}), valid),
            ("globalRanking", "/api/v1/rankings/players?limit=50", None),
            ("mapBoard", board, None),
            ("profile", f"/api/v1/players/{player}/profile", None),
            ("profileHistory", f"/api/v1/players/{player}/profile?history=true", None),
        ]
        metrics = read_load_report(base, endpoints, {"mapSets":10000,"scores":100000,"players":1000,
                                                  "synthetic":True,"transport":"local HTTP"})
        # CI timings are evidence, not release-host acceptance. Correctness
        # and bounded responses are assertions; p95 misses are visible.
        print("W11 read load: " + json.dumps(metrics, ensure_ascii=False))
        (root / "read-load.json").write_text(json.dumps(metrics, indent=2), encoding="utf-8")
    finally:
        sql(f"""
            DELETE FROM global_ranking_v1 WHERE player_id IN
                (SELECT id FROM players WHERE normalized_name LIKE '{prefix}%');
            DELETE FROM verified_scores WHERE attempt_id IN
                (SELECT a.id FROM attempts a JOIN players p ON p.id=a.player_id
                 WHERE p.normalized_name LIKE '{prefix}%');
            DELETE FROM attempts WHERE player_id IN
                (SELECT id FROM players WHERE normalized_name LIKE '{prefix}%');
            DELETE FROM players WHERE normalized_name LIKE '{prefix}%';
        """, timeout=120)
        refresh()

def large_catalog_tests(valid, env):
    # Synthetic inventory only: no 10k media archives or worker jobs.
    # Run after lifecycle tests so these isolated rows cannot affect ranking.
    catalog="/api/v1/maps/downloadable"
    current=request(catalog,valid)["items"][0]["difficultyVersion"]
    prefix="ci-catalog-"
    sql(f"""
        INSERT INTO song_sets(id,owner_id,authoring_id,title,artist,mapper,tags,visibility)
        SELECT md5('catalog-set'||n)::uuid,'{alpha}','{prefix}'||n,
            CASE WHEN n=1 THEN 'Café catalog fixture' ELSE 'Catalog fixture '||n END,
            'Catalog artist',CASE WHEN n%50=0 THEN 'Маппер' ELSE 'Other mapper' END,
            CASE WHEN n%50=0 THEN ARRAY['ФИЛЬТР-10K','test'] ELSE ARRAY['other'] END,
            CASE WHEN n%200=0 THEN 'held' ELSE 'published' END
        FROM generate_series(1,10000) n;
        INSERT INTO difficulties(id,set_id,authoring_id)
        SELECT md5('catalog-diff'||n)::uuid,md5('catalog-set'||n)::uuid,md5('catalog-chart'||n)
        FROM generate_series(1,10000) n;
        INSERT INTO map_publications(id,set_id,archive_sha256,archive_bytes,title,artist,mapper,tags,
            audio_sample_frames,audio_sample_rate,audio_channels,difficulty_version)
        SELECT md5('catalog-package'||n)::uuid,s.id,repeat('a',64),100,s.title,s.artist,s.mapper,s.tags,
            144000,48000,1,{current}
        FROM generate_series(1,10000) n JOIN song_sets s ON s.id=md5('catalog-set'||n)::uuid;
        INSERT INTO revisions(id,difficulty_id,title,gameplay_sha256,manifest_sha256,chart_sha256,audio_sha256,
            package_key,audio_duration_ms,difficulty_version,stars,key_presses,publication,ranked,is_current,
            published_at,package_publication_id,competition_id)
        SELECT md5('catalog-revision'||n)::uuid,md5('catalog-diff'||n)::uuid,'Difficulty',
            repeat('b',64),repeat('c',64),repeat('d',64),repeat('e',64),'sha256/'||repeat('a',64),
            3000,{current},(n/50)%10+1,100,'published',n%100=0,true,now(),
            md5('catalog-package'||n)::uuid,md5('catalog-revision'||n)::uuid
        FROM generate_series(1,10000) n;
        ANALYZE song_sets; ANALYZE difficulties; ANALYZE revisions; ANALYZE map_publications;
    """)
    try:
        # 200 matching tags, 50 hidden, deterministic ties by UUID.
        query={"q":"фильтр-10k","sort":"stars-desc","limit":17}
        found=[]
        started=time.monotonic()
        while True:
            page=request(catalog+"?"+urllib.parse.urlencode(query),valid)
            assert len(page["items"])<=17
            found.extend(page["items"])
            if page["next"] is None: break
            assert page["next"]==found[-1]["revisionId"] and len(found)<=150
            query["after"]=page["next"]
        assert len(found)==150 and len({x["revisionId"] for x in found})==150
        keys=[(x["stars"],x["revisionId"]) for x in found]
        assert keys==sorted(keys,reverse=True)
        assert all(x["mapper"]=="Маппер" for x in found)
        elapsed=time.monotonic()-started
        print(f"10k catalog fixture: {len(found)} rows over 9 pages in {elapsed:.3f}s (HTTP total)")
        filtered=request(catalog+"?"+urllib.parse.urlencode(
            {"q":"маппер","status":"ranked","minStars":2,"maxStars":8,"sort":"stars-asc","limit":100}),valid)["items"]
        expected=[x for x in found if x["ranked"] and 2<=x["stars"]<=8]
        assert filtered==sorted(expected,key=lambda x:(x["stars"],x["revisionId"]))
        nfc=request(catalog+"?"+urllib.parse.urlencode({"q":"CAFÉ catalog fixture"}),valid)["items"]
        assert len(nfc)==1 and nfc[0]["title"].startswith("Café")
        hidden=scalar("SELECT md5('catalog-set'||200)::uuid")
        request("/api/v1/maps/sets/"+hidden,valid,404)
        hidden_revision=scalar("SELECT md5('catalog-revision'||200)::uuid")
        request("/api/v1/revisions/"+hidden_revision+"/package",valid,404)
        assert request(catalog+"?"+urllib.parse.urlencode({"q":"фильтр-10k","after":hidden_revision}),valid)["items"]==[]
        # Flush GIN's pending list after the bulk fixture insert, as normal
        # autovacuum would. Keep the actual cost-based plan in diagnostics.
        scalar("VACUUM (ANALYZE) song_sets")
        statement="""EXPLAIN (ANALYZE,BUFFERS,FORMAT JSON)
            SELECT id FROM song_sets WHERE visibility='published' AND search_text LIKE '%фильтр-10k%'"""
        plan=scalar(statement)
        print("Catalog selective search plan: "+json.dumps(json.loads(plan),ensure_ascii=False))
        assert json.loads(plan)[0]["Plan"]["Actual Rows"]==150
        # Planner costs vary with locale, distribution, cache and PostgreSQL
        # version. Test index eligibility separately, never force production.
        indexed=scalar("SET enable_seqscan=off; "+statement)
        assert "song_sets_search_trgm" in indexed
        assert json.loads(indexed)[0]["Plan"]["Actual Rows"]==150
        large_ranking_load(token(), env)
    finally:
        sql(f"""
            DELETE FROM revisions WHERE difficulty_id IN
                (SELECT d.id FROM difficulties d JOIN song_sets s ON s.id=d.set_id WHERE s.authoring_id LIKE '{prefix}%');
            DELETE FROM map_publications WHERE set_id IN (SELECT id FROM song_sets WHERE authoring_id LIKE '{prefix}%');
            DELETE FROM difficulties WHERE set_id IN (SELECT id FROM song_sets WHERE authoring_id LIKE '{prefix}%');
            DELETE FROM song_sets WHERE authoring_id LIKE '{prefix}%';
        """)

@contextmanager
def running(env):
    # Only the HTTP process uses the dedicated API login. Local operator
    # commands retain the separate trusted fixture credentials.
    api_env = env
    if "LOCUS_TEST_API_CONNECTION" in env:
        api_env = dict(env,ConnectionStrings__Locus=env["LOCUS_TEST_API_CONNECTION"],
                       Deployment__SeparatedDatabaseRoles="true")
    with (root / "api.log").open("w+") as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", base], env=api_env,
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
               Publication__HttpEnabled="true", Attempts__HttpEnabled="true", Delivery__HttpEnabled="true",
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
        delivery_tests(valid)
        publication = publication_tests(env, valid)
        path, random_path, revision = attempt_tests(valid, publication)
        verification_tests(env, valid, path, random_path, revision)
        publication_updates(env, valid)
        large_catalog_tests(token(), env)
        request("/api/v1/maps?q=private-query-log-fixture")
        request("/api/v1/unknown-private-route-fixture", expected=401)
        request("/api/v1/unknown-private-route-fixture", token(), expected=404)
        sql(f"DELETE FROM player_identities WHERE issuer='{issuer}' AND subject='alpha'")
        request(bearer=valid, expected=403)
        request("/api/v1/maps")
    log_text = (root / "api.log").read_text(encoding="utf-8")
    # Raw URL values and bearer credentials must not appear in completion
    # logging, including a request without a matching route.
    assert "private-query-log-fixture" not in log_text
    assert "unknown-private-route-fixture" not in log_text
    assert valid not in log_text
    events = []
    for line in log_text.splitlines():
        try:
            event = json.loads(line)
        except ValueError:
            continue
        if event.get("Category") == "Locus.Http" and event.get("EventId") == 1000:
            events.append(event["State"])
    assert any(e["Route"] == "/api/v1/maps" and e["StatusCode"] == 200 for e in events)
    assert any(e["Route"] == "(unmatched)" and e["StatusCode"] == 401 for e in events)
    assert any(e["Route"] == "(unmatched)" and e["StatusCode"] == 404 for e in events)
    assert all(e["ElapsedMs"] >= 0 and e["RequestId"] for e in events)
    # Alpha was deliberately unlinked above; exercise the production
    # email/lifetime policy with the independent still-linked subject.
    with running(dict(env,Auth__MaxAccessTokenSeconds="120",Auth__RequireVerifiedEmail="true",
                      Registration__InvitesEnabled="true")):
        def production_token(subject="beta",**claims):
            now=int(time.time())
            values=dict(iat=now,exp=now+120,email_verified=True)
            values.update(claims)
            return token(subject,**values)
        assert request(bearer=production_token())["id"]==beta
        request(bearer=token("beta",email_verified=True),expected=401)
        now=int(time.time())
        for invalid in (production_token(iat=now+60,exp=now+120),
                        production_token(iat=None),production_token(exp=now+121,iat=now)):
            request(bearer=invalid,expected=401)
        for unverified in (production_token(email_verified=False),
                           production_token(email_verified="true"),
                           production_token(email_verified=None)):
            request(bearer=unverified,expected=403)
            request("/api/v1/account/register",unverified,403,"PUT",
                    b'{"acceptInvite":true}',{"Content-Type":"application/json"})
        # Privacy/status remain available to a verified signed subject even
        # when gameplay access is denied by the email policy.
        request("/api/v1/account/privacy",production_token(email_verified=False))
        request("/api/v1/account/status",production_token(email_verified=False))
    with running(dict(env,Registration__InvitesEnabled="true")):
        invitation_tests(env)
        privacy_tests(env)
    # Offline retirement is a separate operator action, not an automatic
    # consequence of creating a deletion receipt.
    retirement_subject="ci-retirement-"+uuid.uuid4().hex
    retirement_name="Retire_"+uuid.uuid4().hex[:12]
    retirement_player=None
    retirement_request=None
    def retirement_operator(*args,expected=0):
        proc=subprocess.run(["dotnet",str(dll),*args],env=env,capture_output=True,text=True,timeout=40)
        assert proc.returncode==expected,(proc.stdout,proc.stderr)
        return json.loads(proc.stdout) if expected==0 else None
    retirement_operator("invitations","issue",retirement_subject,retirement_name)
    try:
        with running(dict(env,Registration__InvitesEnabled="true")):
            bearer=token(retirement_subject)
            retirement_player=request("/api/v1/account/register",bearer,200,"PUT",
                b'{"acceptInvite":true}',{"Content-Type":"application/json"})["id"]
            receipt=request("/api/v1/account/privacy/deletion",bearer,200,"PUT",
                b'{"expectedVersion":0,"confirm":true}',{"Content-Type":"application/json"})
            retirement_request=receipt["deletion"]["id"]
            retirement_operator("privacy","retire",retirement_request,"--offline","--provider-disabled",expected=1)
            assert request("/api/v1/me",bearer)["id"]==retirement_player
        retirement_operator("privacy","retire",retirement_request,expected=1)
        # Keep a separate-role connection open explicitly, independent of
        # HTTP pool timing. The offline guard must see another role even
        # when its backend_type is hidden by PostgreSQL's stats permissions.
        with subprocess.Popen(["psql","-X","-qAt","-v","ON_ERROR_STOP=1","-h","127.0.0.1",
                               "-U","locus","-d","locus"],stdin=subprocess.PIPE,
                              stdout=subprocess.PIPE,text=True) as peer:
            try:
                peer.stdin.write("SELECT 'held';\n")
                peer.stdin.flush()
                assert peer.stdout.readline().strip()=="held"
                retirement_operator("privacy","retire",retirement_request,"--offline","--provider-disabled",expected=1)
            finally:
                peer.stdin.close()
                assert peer.wait(timeout=10)==0
        retired=retirement_operator("privacy","retire",retirement_request,"--offline","--provider-disabled")
        assert retired=={"requestId":retirement_request,"playerId":retirement_player,"state":"retired"}
        assert retirement_operator("privacy","retire",retirement_request,"--offline","--provider-disabled")==retired
        assert scalar(f"SELECT count(*) FROM player_identities WHERE player_id='{retirement_player}'")=="0"
        assert scalar(f"SELECT count(*) FROM account_invitations WHERE player_id='{retirement_player}'")=="0"
        assert scalar(f"SELECT count(*) FROM players WHERE id='{retirement_player}' AND NOT active AND display_name LIKE 'Retired_%'")=="1"
        assert scalar(f"SELECT count(*) FROM moderation_audit WHERE target_id='{retirement_player}' AND action='retire'")=="1"
        assert scalar(f"SELECT state FROM privacy_requests WHERE id='{retirement_request}'")=="pending"
        with running(dict(env,Registration__InvitesEnabled="true")):
            request("/api/v1/me",bearer,403)
            request("/api/v1/account/privacy",bearer,403)
            request("/api/v1/account/register",bearer,403,"PUT",b'{"acceptInvite":true}',{"Content-Type":"application/json"})
        retirement_operator("privacy","resolve",retirement_request,"fulfilled")
    finally:
        if retirement_player:
            sql(f"DELETE FROM moderation_audit WHERE target_id='{retirement_player}'; DELETE FROM privacy_requests WHERE player_id='{retirement_player}'; DELETE FROM account_invitations WHERE player_id='{retirement_player}'; DELETE FROM player_identities WHERE player_id='{retirement_player}'; DELETE FROM players WHERE id='{retirement_player}'")
        sql(f"DELETE FROM account_invitations WHERE subject='{retirement_subject}'")
    # Read-only maintenance blocks mutating methods before body
    # admission, preserving reads and existing receipt identities.
    with running(dict(env,Maintenance__ReadOnly="true",Maintenance__RetryAfterSeconds="45",
                      Registration__InvitesEnabled="true")):
        bearer=token("beta")
        assert request("/api/v1/service")=={"mode":"read-only","retryAfterSeconds":45}
        assert request("/api/v1/me",bearer)["serviceMode"]=="read-only"
        request("/api/v1/maps")
        request("/api/v1/account/privacy",bearer)
        for path in ("/api/v1/attempts/"+str(uuid.uuid4()),
                     "/api/v1/map-publications/"+str(uuid.uuid4())+"?base=none&rights=1",
                     "/api/v1/account/register","/api/v1/account/privacy/export",
                     "/api/v1/moderation/accounts/"+str(uuid.uuid4()),
                     "/api/v1/future-mutation"):
            req=urllib.request.Request(base+path,data=b"not a valid request",method="PUT")
            try:
                with urllib.request.urlopen(req,timeout=5):
                    raise AssertionError("Maintenance accepted a mutation")
            except urllib.error.HTTPError as error:
                with error:
                    assert error.code==503 and error.headers["Retry-After"]=="45"
                    assert error.headers["Cache-Control"]=="no-store"
        assert request("/health/ready")["status"]=="ready"
    # A separate constrained API process exercises pre-auth concurrency
    # without changing the budgets or data of the preceding full suite.
    limited = dict(env, Limits__ConcurrentRequests="1", Limits__RequestsPerSecond="512",
                   Limits__RequestBurst="1024")
    with running(limited):
        # Expect/Continue is emitted when the admitted, authorized
        # handler first reads its body. Do not race a probe against a
        # request that has not yet acquired the sole concurrency permit.
        path="/api/v1/attempts/"+str(uuid.uuid4())
        with socket.create_connection(("127.0.0.1",5080),timeout=10) as connection:
            connection.sendall((f"PUT {path} HTTP/1.1\r\nHost: 127.0.0.1:5080\r\n"
                f"Authorization: Bearer {token('beta')}\r\nContent-Type: application/json\r\n"
                "Content-Length: 2\r\nExpect: 100-continue\r\nConnection: close\r\n\r\n").encode("ascii"))
            with connection.makefile("rb") as wire:
                assert wire.readline().startswith(b"HTTP/1.1 100 "), "PUT was not admitted"
                assert wire.readline()==b"\r\n"
                req=urllib.request.Request(base+"/api/v1/maps",headers={"X-Forwarded-For":"203.0.113.1"})
                try:
                    with urllib.request.urlopen(req,timeout=2):
                        raise AssertionError("Concurrent request admission did not reject")
                except urllib.error.HTTPError as error:
                    with error:
                        assert error.code==429 and error.headers["Retry-After"]=="1"
                assert request("/health/live")["status"]=="ok"
                connection.sendall(b"{}")
                assert wire.readline().startswith(b"HTTP/1.1 400 ")
                # Drain until closure; the request permit is released.
                wire.read()
        request("/api/v1/maps")
    # Low-rate budget is process-wide and independent of forwarded IP.
    limited = dict(env, Limits__ConcurrentRequests="64", Limits__RequestsPerSecond="1",
                   Limits__RequestBurst="2")
    with running(limited):
        rejected=False
        for i in range(8):
            req=urllib.request.Request(base+"/api/v1/maps",
                headers={"X-Forwarded-For":f"203.0.113.{i+1}"})
            try:
                with urllib.request.urlopen(req,timeout=2) as response:
                    assert response.status==200
            except urllib.error.HTTPError as error:
                with error:
                    assert error.code==429 and error.headers["Retry-After"]=="1"
                rejected=True
                break
        assert rejected
        assert request("/health/live")["status"]=="ok"
        time.sleep(1.2)
        request("/api/v1/maps")
    # Exercise actual authenticated ingress and delivery through the broker
    # as a distinct system UID. Existing private-stand tests remain intact.
    from blob_broker import boundary
    with boundary(dll,transport=False) as broker:
        source_store=Path(env["LOCUS_OBJECT_ROOT"])
        candidates=scalar("""
            SELECT r.id||'|'||p.archive_sha256||'|'||p.archive_bytes
            FROM revisions r JOIN difficulties d ON d.id=r.difficulty_id
            JOIN song_sets s ON s.id=d.set_id
            JOIN map_publications p ON p.id=r.package_publication_id
            WHERE r.publication='published' AND s.visibility='published'
              AND r.package_key='sha256/'||p.archive_sha256
              AND r.difficulty_version=p.difficulty_version
              AND NOT EXISTS(SELECT 1 FROM revisions sibling
                 WHERE sibling.package_publication_id=p.id AND sibling.publication<>'published')
            ORDER BY r.is_current DESC,r.id
            """).splitlines()
        for candidate in candidates:
            revision,digest,size=candidate.split("|")
            archive=source_store/digest[:2]/digest
            if archive.is_file():
                break
        else:
            raise AssertionError("No real published archive for broker delivery")
        broker.owner("object","put",archive,digest,size)
        subject="broker-"+uuid.uuid4().hex
        name="Broker_"+uuid.uuid4().hex[:12]
        player=subprocess.check_output(["dotnet",str(dll),"provision-player",subject,name],
                                       env=env,text=True,timeout=40).strip()
        config={k:env[k] for k in ("Auth__Issuer","Auth__Audience","Publication__HttpEnabled",
                                  "Attempts__HttpEnabled","Delivery__HttpEnabled")}
        config.update(ConnectionStrings__Locus=env["LOCUS_TEST_API_CONNECTION"],
                      Deployment__SeparatedDatabaseRoles="true",Deployment__SeparatedObjectStore="true")
        try:
            with broker.api(config,base):
                bearer=token(subject)
                assert request(bearer=bearer)["id"]==player
                route="/api/v1/revisions/"+revision+"/package/archive"
                with urllib.request.urlopen(urllib.request.Request(base+route,
                        headers={"Authorization":"Bearer "+bearer}),timeout=20) as response:
                    assert response.read()==archive.read_bytes()
                    assert response.headers["X-Content-SHA256"]==digest
                request_id=str(uuid.uuid4())
                path="/api/v1/map-publications/"+request_id
                data=b"broker ingress "+uuid.uuid4().bytes
                hash_value=hashlib.sha256(data).hexdigest()
                headers={"Content-Type":"application/octet-stream","X-Content-SHA256":hash_value}
                # Failure does not create a queued job; a retry after broker
                # restart must reconcile the exact same durable reservation.
                broker.stop(crash=True)
                request("/health/ready",expected=503)
                assert request("/health/live")["status"]=="ok"
                request(path+"?base=none&rights=1",bearer,503,"PUT",data,headers)
                assert request(path,bearer)["state"]=="retryable"
                broker.start()
                assert request("/health/ready")["status"]=="ready"
                receipt=request(path+"?base=none&rights=1",bearer,202,"PUT",data,headers)
                assert receipt["state"]=="queued" and receipt["uploadRuns"]==2
                assert (broker.store/hash_value[:2]/hash_value).read_bytes()==data
                request(path,token("beta"),404)
        finally:
            sql(f"DELETE FROM publication_jobs WHERE owner_id='{player}'; "
                f"DELETE FROM player_identities WHERE player_id='{player}'; "
                f"DELETE FROM players WHERE id='{player}'")
    print("Authenticated broker ingress/recovery and archive delivery under separate UID passed.")
    if os.environ.get("LOCUS_PRODUCT_FIXTURE"):
        with running(env):
            converted_product(env, Path(os.environ["LOCUS_PRODUCT_FIXTURE"]))
    env.pop("Auth__Issuer")
    env.pop("Auth__Audience")
    env.pop("Publication__HttpEnabled")
    env.pop("Attempts__HttpEnabled")
    env.pop("Delivery__HttpEnabled")
    with running(env):
        request(bearer=token("beta"), expected=401)
        request("/api/v1/maps")
finally:
    server.shutdown()
    server.server_close()
    thread.join(timeout=5)
print("Authentication and active-player authorization passed.")
