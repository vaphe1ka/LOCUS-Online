"""Real workers, durable objects, PostgreSQL publication and catalog visibility."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import time
import urllib.request
import zipfile

dll, root = map(lambda s: Path(s).resolve(), sys.argv[1:3])
stage = root / "stage"
env = dict(os.environ, LOCUS_OBJECT_ROOT=str(root / "objects"))
owner = "00000000-0000-0000-0000-000000000011"
other = "00000000-0000-0000-0000-000000000012"
disabled = "00000000-0000-0000-0000-000000000013"

def sql(statement):
    p = subprocess.run(["psql", "-X", "-qAt", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1",
                        "-U", "locus", "-d", "locus", "-c", statement],
                       capture_output=True, text=True, timeout=30)
    assert p.returncode == 0, (statement, p.stderr)
    return p.stdout.strip()

def publish(path, player=owner, expected=0):
    for file in stage.iterdir():
        file.unlink()
    p = subprocess.run(["dotnet", str(dll), "publish-map", player, str(path), str(stage)],
                       env=env, capture_output=True, text=True, timeout=450)
    assert p.returncode == expected, (p.returncode, p.stdout, p.stderr)
    if expected == 1:
        assert not p.stdout
        return None
    return json.loads(p.stdout)

sql(f"""INSERT INTO players(id,display_name,normalized_name,active) VALUES
 ('{owner}','Publisher','publisher',true),
 ('{other}','Second publisher','second publisher',true),
 ('{disabled}','Disabled publisher','disabled publisher',false)""")
good = root / "prepared.locuspack"
publish(good, disabled, 1)
publish(good, "00000000-0000-0000-0000-000000000099", 1)
assert not list(stage.iterdir())
assert sql("SELECT count(*) FROM map_publications") == "0"
assert publish(root / "invalid-timing.locuspack", expected=2)["ok"] is False
assert sql("SELECT count(*) FROM map_publications") == "0"

first = publish(good)
assert publish(good) == first
assert len(first["difficulties"]) == 1
revision = first["difficulties"][0]["revisionId"]
package = first["publicationId"]
set_id = first["setId"]
archive_hash = hashlib.sha256(good.read_bytes()).hexdigest()
assert sql(f"SELECT archive_sha256 FROM map_publications WHERE id='{package}'") == archive_hash
assert sql(f"SELECT count(*) FROM map_publication_files WHERE publication_id='{package}'") == "4"
thumbnail=sql(f"SELECT thumbnail_sha256 FROM map_publications WHERE id='{package}'")
assert len(thumbnail)==64
pixels=(root/"objects"/thumbnail[:2]/thumbnail).read_bytes()
assert len(pixels)==192*108*3 and hashlib.sha256(pixels).hexdigest()==thumbnail
assert sql(f"""SELECT count(*) FROM revisions WHERE id='{revision}' AND
 package_publication_id='{package}' AND is_current AND NOT ranked AND publication='published'
 AND audio_duration_ms=3000 AND package_key='sha256/{archive_hash}'""") == "1"

# Build a second valid package with identical authoring IDs but changed metadata.
class Utf8ZipInfo(zipfile.ZipInfo):
    def _encodeFilenameFlags(self):
        return self.filename.encode("utf-8"), self.flag_bits | 0x800

with zipfile.ZipFile(good) as archive:
    data = {name: archive.read(name) for name in archive.namelist()}
manifest = json.loads(data["set.locus.json"])
manifest["title"] = "Publication revision two"
data["set.locus.json"] = json.dumps(manifest).encode()
new = root / "publication-v2.locuspack"
with zipfile.ZipFile(new, "w", compression=zipfile.ZIP_STORED) as archive:
    for name, content in data.items():
        archive.writestr(Utf8ZipInfo(name), content)

# Inject a trusted DB-side failure after writing inventory and clearing
# the previous current pointer. All metadata must roll back.
sql("""CREATE FUNCTION ci_reject_publication() RETURNS trigger LANGUAGE plpgsql AS $ci$
BEGIN RAISE EXCEPTION 'injected publication failure'; END; $ci$;
CREATE TRIGGER ci_reject_publication BEFORE INSERT ON revisions
FOR EACH ROW EXECUTE FUNCTION ci_reject_publication()""")
try:
    publish(new, expected=1)
    assert sql("SELECT count(*) FROM map_publications") == "1"
    assert sql(f"SELECT is_current FROM revisions WHERE id='{revision}'") == "t"
finally:
    sql("DROP TRIGGER ci_reject_publication ON revisions; DROP FUNCTION ci_reject_publication()")

second = publish(new)
new_revision = second["difficulties"][0]["revisionId"]
assert second["setId"] == set_id and new_revision != revision
assert second["difficulties"][0]["difficultyId"] == first["difficulties"][0]["difficultyId"]
assert publish(good) == first  # historical retry must not revert the set
assert sql(f"SELECT is_current FROM revisions WHERE id='{revision}'") == "f"
assert sql(f"SELECT is_current FROM revisions WHERE id='{new_revision}'") == "t"
assert sql(f"SELECT title FROM song_sets WHERE id='{set_id}'") == "Publication revision two"

# The same authoring IDs from another account cannot mutate the first set.
isolated = publish(good, other)
assert isolated["setId"] != set_id
assert isolated["difficulties"][0]["difficultyId"] != first["difficulties"][0]["difficultyId"]
assert sql("SELECT count(*) FROM map_publications") == "3"

base = "http://127.0.0.1:5080"
with (root / "publication-api.log").open("w+") as log:
    server = subprocess.Popen(["dotnet", str(dll), "--urls", base], stdout=log, stderr=subprocess.STDOUT)
    try:
        for _ in range(60):
            try:
                with urllib.request.urlopen(base + "/health/ready", timeout=5):
                    break
            except OSError:
                assert server.poll() is None
                time.sleep(.5)
        else:
            raise AssertionError("API not ready")
        with urllib.request.urlopen(base + "/api/v1/maps", timeout=5) as response:
            items = json.load(response)["items"]
        current = {x["revisionId"]: x for x in items}
        assert revision not in current and new_revision in current
        assert current[new_revision]["title"] == "Publication revision two"
        assert not current[new_revision]["ranked"]
        assert isolated["difficulties"][0]["revisionId"] in current
    finally:
        server.terminate()
        try:
            server.wait(timeout=10)
        except subprocess.TimeoutExpired:
            server.kill()
            server.wait()
print("Transactional map publication passed.")
