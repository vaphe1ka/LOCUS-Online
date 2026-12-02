"""Exercise actual HTTP routes and the production C++ process adapter."""
import json
import os
from pathlib import Path
import subprocess
import sys
import time
import urllib.error
import urllib.request

dll = Path(sys.argv[1]).resolve()
fixture = Path(sys.argv[2]).resolve()
root = Path(sys.argv[3]).resolve()
root.mkdir(parents=True, exist_ok=True)
stage = root / "stage"
stage.mkdir(exist_ok=True)
subprocess.run([str(fixture), str(root)], check=True)

def worker(*args, expected=0):
    proc = subprocess.run(["dotnet", str(dll), "worker", *map(str, args)],
                          capture_output=True, text=True, timeout=70)
    assert proc.returncode == expected, (proc.returncode, proc.stdout, proc.stderr)
    value = json.loads(proc.stdout)
    assert value["protocolVersion"] == 2 and value["ok"] == (expected == 0), value
    return value

inspection = worker("inspect", root / "fixture.locuspack", stage)
chart = inspection["difficulties"][0]
assert inspection["mediaValidated"] is False
job = ("verify", stage, chart["difficultyId"], chart["gameplaySha256"], 3000, 100, 0, 0)
score = worker(*job, root / "valid.replay")
assert score["grades"]["perfect"] == 3 and score["rankApproved"] is False
# Real worker outputs serve as golden fixtures for adversarial contract tests.
(root / "inspection.json").write_text(json.dumps(inspection))
(root / "score.json").write_text(json.dumps(score))
worker(*job, root / "offset.replay", expected=2)

subprocess.run(["dotnet", str(dll), "refresh-ranking"], check=True, timeout=130)

base = "http://127.0.0.1:5080"
def request(path, status=200, method="GET"):
    req = urllib.request.Request(base + path, method=method)
    try:
        with urllib.request.urlopen(req, timeout=5) as r:
            assert r.status == status, (path, r.status)
            return json.load(r)
    except urllib.error.HTTPError as e:
        assert e.code == status, (path, e.code, e.read())
        return None

api_env = os.environ.copy()
if "LOCUS_TEST_API_CONNECTION" in api_env:
    api_env.update(ConnectionStrings__Locus=api_env["LOCUS_TEST_API_CONNECTION"],
                   Deployment__SeparatedDatabaseRoles="true")
with (root / "server.log").open("w+") as log:
    server = subprocess.Popen(["dotnet", str(dll), "--urls", base], env=api_env,
                              stdout=log, stderr=subprocess.STDOUT)
    try:
        for _ in range(60):
            try:
                request("/health/live")
                break
            except (OSError, urllib.error.URLError):
                if server.poll() is not None:
                    raise RuntimeError("Server exited")
                time.sleep(0.5)
        else:
            raise RuntimeError("Server did not start")
        assert request("/health/ready")["schemaVersion"] == 37
        first = request("/api/v1/maps?limit=1")
        assert len(first["items"]) == 1 and first["next"]
        second = request("/api/v1/maps?limit=1&after=" + first["next"])
        assert len(second["items"]) == 1 and second["next"] is None
        assert first["items"][0]["revisionId"] != second["items"][0]["revisionId"]
        request("/api/v1/maps?limit=101", 400)
        assert request("/api/v1/players/00000000-0000-0000-0000-000000000001")["displayName"] == "Alpha"
        request("/api/v1/players/00000000-0000-0000-0000-000000000003", 404)
        board = request("/api/v1/revisions/30000000-0000-0000-0000-000000000001/leaderboard")
        assert [x["pp"] for x in board["items"]] == [20, 15], board
        unranked=request("/api/v1/revisions/30000000-0000-0000-0000-000000000002/leaderboard")
        assert not unranked["ranked"] and unranked["policyVersion"]==1 and unranked["items"]==[]
        assert board["ranked"] and all(x["rankApproved"] for x in board["items"])
        board_path="/api/v1/revisions/30000000-0000-0000-0000-000000000001/leaderboard"
        one=request(board_path+"?limit=1&playerId=00000000-0000-0000-0000-000000000002&ratePercent=100&modFlags=0")
        assert one["firstRank"]==1 and one["ownRank"]==2 and one["next"]==one["items"][0]["attemptId"]
        two=request(board_path+"?limit=1&after="+one["next"]+"&ratePercent=100&modFlags=0")
        assert two["firstRank"]==2 and two["items"]==board["items"][1:] and two["next"] is None
        assert request(board_path+"?ratePercent=125")["items"]==[]
        assert request(board_path+"?after=40000000-0000-0000-0000-000000000001")["items"]==[] # not a best score
        request(board_path+"?modFlags=64",400)
        request("/api/v1/revisions/30000000-0000-0000-0000-000000000003/leaderboard", 404)
        profile = request("/api/v1/players/00000000-0000-0000-0000-000000000001/profile")
        assert profile["rankedRevisions"] == 1 and profile["performanceVersion"] == 4, profile
        assert [x["pp"] for x in profile["items"]] == [20], profile
        assert profile["items"][0]["attemptId"] == board["items"][0]["attemptId"]
        assert (profile["rankingVersion"],profile["totalPp"],profile["rank"]) == (1,20,1), profile
        beta = request("/api/v1/players/00000000-0000-0000-0000-000000000002/profile")
        assert beta["rankedRevisions"] == 1 and [x["pp"] for x in beta["items"]] == [15], beta
        assert (beta["totalPp"],beta["rank"]) == (15,2), beta
        request("/api/v1/players/00000000-0000-0000-0000-000000000003/profile", 404)
        request("/api/v1/players/00000000-0000-0000-0000-000000000099/profile", 404)
        ranking = request("/api/v1/rankings/players")
        assert ranking["rankingVersion"] == 1 and ranking["performanceVersion"] == 4, ranking
        assert [(x["displayName"],x["totalPp"],x["rankedDifficulties"]) for x in ranking["items"]] == [
            ("Alpha",20,1),("Beta",15,1)], ranking
        assert request("/api/v1/rankings/players?limit=1")["items"] == ranking["items"][:1]
        request("/api/v1/rankings/players?limit=101",400)
        def sql(statement):
            subprocess.run(["psql","-X","-v","ON_ERROR_STOP=1","-h","127.0.0.1",
                            "-U","locus","-d","locus","-c",statement],check=True,timeout=30)
        try:
            sql("UPDATE verified_scores SET rank_approved=false WHERE attempt_id='40000000-0000-0000-0000-000000000002'")
            subprocess.run(["dotnet",str(dll),"refresh-ranking"],check=True,timeout=130)
            changed=request("/api/v1/rankings/players")
            assert [(x["displayName"],x["totalPp"]) for x in changed["items"]]==[("Beta",15),("Alpha",10)], changed
            updated=request("/api/v1/players/00000000-0000-0000-0000-000000000001/profile")
            assert (updated["totalPp"],updated["rank"])==(10,2), updated
        finally:
            sql("UPDATE verified_scores SET rank_approved=true WHERE attempt_id='40000000-0000-0000-0000-000000000002'")
            subprocess.run(["dotnet",str(dll),"refresh-ranking"],check=True,timeout=130)
        request("/api/v1/me", 401)
        # No write route: framework may challenge via the fallback policy.
        try:
            urllib.request.urlopen(urllib.request.Request(base + "/api/v1/maps", method="POST"), timeout=5)
            raise AssertionError("Unexpected write route")
        except urllib.error.HTTPError as e:
            assert e.code in (401, 405), e.code
    finally:
        server.terminate()
        try:
            server.wait(timeout=10)
        except subprocess.TimeoutExpired:
            server.kill()
            server.wait()
        log.seek(0)
        print(log.read())
print("Backend smoke passed.")
