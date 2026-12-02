"""Static validation of the versioned systemd deployment contract."""
import configparser
from pathlib import Path
import shutil
import subprocess

root=Path(__file__).resolve().parents[2]/"infra/release/systemd"
def read(name):
    config=configparser.ConfigParser(interpolation=None,strict=False)
    config.optionxform=str
    config.read(root/name)
    return config

target=read("locus-online.target")
names=("locus-blob-broker.service","locus-scheduler.service","locus-api.service")
assert set(target["Unit"]["Wants"].split())==set(names)
for name in names:
    config=read(name)
    unit,service=config["Unit"],config["Service"]
    assert unit["PartOf"]=="locus-online.target"
    assert service["Type"]=="notify" and service["NotifyAccess"]=="main"
    assert service["Restart"]=="on-failure" and service["KillMode"]=="mixed"
    assert service["NoNewPrivileges"]=="yes" and service["CapabilityBoundingSet"]==""
    assert service["ExecStart"].startswith("/usr/bin/env dotnet /opt/locus/current/Locus.Server.dll ")
    assert service["User"] in ("locus-storage","locus-api")
api=read(names[2])
scheduler=read(names[1])
broker=read(names[0])
assert api["Service"]["User"]!=scheduler["Service"]["User"]==broker["Service"]["User"]
assert api["Service"]["SupplementaryGroups"]=="locus-object"
assert api["Service"]["ProtectSystem"]=="strict"
assert api["Service"]["ExecStart"].endswith(" --urls http://127.0.0.1:5080")
assert scheduler["Service"]["TimeoutStopSec"]=="10min"
assert set(names[:2])<=set(api["Unit"]["After"].split())
assert names[0] in scheduler["Unit"]["After"].split()
assert "scheduler.env" not in (root/names[0]).read_text()
assert "ConnectionStrings__Locus" not in (root/"storage.env.example").read_text()
assert "Publication__HttpEnabled=false" in (root/"api.env.example").read_text()
assert "Maintenance__ReadOnly=true" in (root/"api.env.example").read_text()
assert "LOCUS_WORKER_DAEMON=rootless" in (root/names[1]).read_text()
assert "Deployment__SeparatedObjectStore=true" in (root/names[2]).read_text()
assert "Auth__MaxAccessTokenSeconds=120" in (root/names[2]).read_text()
assert "Auth__RequireVerifiedEmail=true" in (root/names[2]).read_text()
assert "Deployment__SeparatedDatabaseRoles=true" in (root/names[2]).read_text()
assert "Deployment__SeparatedDatabaseRoles=true" in (root/names[1]).read_text()
if shutil.which("systemd-analyze"):
    subprocess.run(["systemd-analyze","verify","--man=no",*[str(root/n) for n in names],
                    str(root/"locus-online.target")],check=True,timeout=30)
print("Separated systemd service contracts passed.")
