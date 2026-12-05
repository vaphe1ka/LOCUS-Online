"""Exercise the launcher against disposable local Git history, never a real stand."""
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

def run(*args, **kw):
    return subprocess.run(args, check=True, text=True, **kw)

def git(repo, *args):
    run("git", "-C", str(repo), *args, stdout=subprocess.DEVNULL)

with tempfile.TemporaryDirectory() as directory:
    root = Path(directory)
    upstream, local = root / "upstream", root / "local"
    git(root, "init", "-b", "main", str(upstream))
    git(upstream, "config", "user.email", "ci@example.invalid")
    git(upstream, "config", "user.name", "CI")
    shutil.copyfile(Path(__file__).resolve().parents[2] / "build_and_run.sh", upstream / "build_and_run.sh")
    (upstream / "infra/dev").mkdir(parents=True)
    (upstream / "infra/dev/stand.sh").write_text('printf "%s\\n" "$1" >> "$LOCUS_LAUNCHER_TEST_LOG"\n')
    git(upstream, "add", ".")
    git(upstream, "commit", "-m", "fixture")
    git(root, "clone", str(upstream), str(local))
    (upstream / "marker").write_text("new revision")
    git(upstream, "add", ".")
    git(upstream, "commit", "-m", "update")
    log = root / "calls"
    env = dict(os.environ, LOCUS_LAUNCHER_TEST_LOG=str(log))
    env.pop("LOCUS_SKIP_PULL", None)
    if os.getuid() == 0:
        # Production launcher deliberately refuses root; CI uses a non-root runner.
        result = subprocess.run(["bash", str(local / "build_and_run.sh")], env=env)
        assert result.returncode != 0 and not log.exists()
    else:
        run("bash", str(local / "build_and_run.sh"), env=env)
        assert (local / "marker").read_text() == "new revision"
        assert log.read_text().splitlines() == ["build"]
        (local / "marker").write_text("local edits")
        result = subprocess.run(["bash", str(local / "build_and_run.sh"), "api"], env=env)
        assert result.returncode != 0 and log.read_text().splitlines() == ["build"]
        assert (local / "marker").read_text() == "local edits"
        run("bash", str(local / "build_and_run.sh"), "scheduler", env=dict(env, LOCUS_SKIP_PULL="1"))
        assert log.read_text().splitlines() == ["build", "build", "scheduler"]
        assert (local / "marker").read_text() == "local edits"
print("Developer launcher checks passed")
