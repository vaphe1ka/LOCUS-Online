"""Exercise the actual Unix broker under distinct Linux identities."""
import contextlib
import fcntl
import hashlib
import json
import os
from pathlib import Path
import pwd
import shutil
import select
import stat
import subprocess
import tempfile
import time

USER = "locus-blob-api-ci"


class Boundary:
    def __init__(self, dll, root):
        self.root = root
        self.store = root / "objects"
        self.socket_dir = root / "socket"
        self.socket = self.socket_dir / "blob.sock"
        self.store.mkdir()
        self.socket_dir.mkdir()
        account = pwd.getpwnam(USER)
        for directory, mode in ((self.store, "0750"), (self.socket_dir, "2750")):
            subprocess.run(["sudo", "-n", "chgrp", str(account.pw_gid), str(directory)], check=True)
            subprocess.run(["sudo", "-n", "chmod", mode, str(directory)], check=True)
        app = root / "app"
        shutil.copytree(dll.parent, app)
        self.dll = app / dll.name
        # The HTTP host uses a physical content-root file provider and
        # .NET may access per-user configuration. Do not inherit the
        # runner's repository CWD or the nologin account's absent HOME.
        home = root / "api-home"
        home.mkdir(mode=0o700)
        subprocess.run(["sudo","-n","chown",f"{account.pw_uid}:{account.pw_gid}",str(home)],check=True)
        self.dotnet = shutil.which("dotnet")
        assert self.dotnet
        self.env = dict(os.environ, LOCUS_OBJECT_ROOT=str(self.store),
                        LOCUS_OBJECT_SHARED_GID=str(account.pw_gid),
                        LOCUS_OBJECT_OWNER_UID=str(os.getuid()),
                        LOCUS_OBJECT_BROKER_SOCKET=str(self.socket))
        self.client_env = {
            "LOCUS_OBJECT_ROOT": str(self.store),
            "LOCUS_OBJECT_SHARED_GID": str(account.pw_gid),
            "LOCUS_OBJECT_OWNER_UID": str(os.getuid()),
            "LOCUS_OBJECT_BROKER_SOCKET": str(self.socket),
            "DOTNET_ROOT": str(Path(self.dotnet).resolve().parent),
            "PATH": os.environ["PATH"],
            "HOME": str(home),
            "DOTNET_CLI_HOME": str(home),
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_NOLOGO": "1",
        }
        self.broker = None

    def command(self, *args, extra=None):
        env = self.client_env | (extra or {})
        return ["sudo", "-n", "-u", USER, "--", "env", "-i",
                *(f"{k}={v}" for k, v in env.items()),
                self.dotnet, str(self.dll), *map(str, args)]

    def client(self, *args, expected=0, extra=None):
        p = subprocess.run(self.command("blob-client", *args, extra=extra),
                           capture_output=True, text=True, timeout=30)
        assert p.returncode == expected, (args, p.stdout, p.stderr)
        return json.loads(p.stdout) if expected == 0 else None

    def owner(self, *args, expected=0):
        p = subprocess.run([self.dotnet, str(self.dll), *map(str, args)], env=self.env,
                           capture_output=True, text=True, timeout=30)
        assert p.returncode == expected, (args, p.stdout, p.stderr)
        return json.loads(p.stdout) if expected == 0 else None

    def start(self):
        assert self.broker is None
        # The broker has no SQL connection string or worker configuration.
        env = {k: v for k, v in self.env.items() if k.startswith("LOCUS_OBJECT_")
               or k in ("PATH", "HOME", "DOTNET_ROOT")}
        # A local datagram receiver emulates systemd's notify socket.
        import socket
        notify_path=str(self.root/"notify.sock")
        with socket.socket(socket.AF_UNIX,socket.SOCK_DGRAM) as notify:
            notify.bind(notify_path)
            notify.settimeout(20)
            env["NOTIFY_SOCKET"]=notify_path
            # Explicitly poison external endpoint configuration. The empty
            # broker host must not inherit these network listeners.
            env["ASPNETCORE_URLS"]="http://127.0.0.1:5098"
            env["Kestrel__Endpoints__Injected__Url"]="http://127.0.0.1:5099"
            self.broker = subprocess.Popen([self.dotnet, str(self.dll), "blob-broker"],
                                           env=env, stdout=subprocess.PIPE,
                                           stderr=subprocess.PIPE, text=True)
            try:
                # Detect premature exit immediately rather than masking its
                # failure with a notification timeout or cleanup assertion.
                ready, _, _ = select.select([notify,self.broker.stderr], [], [], 20)
                if self.broker.stderr in ready:
                    proc,self.broker=self.broker,None
                    if proc.poll() is None:
                        proc.terminate()
                    raise AssertionError(("Broker startup failed",proc.communicate(timeout=10)))
                assert notify in ready,"Broker startup notification missing"
                assert notify.recv(128)==b"READY=1"
            finally:
                Path(notify_path).unlink()
        ready, _, _ = select.select([self.broker.stdout], [], [], 20)
        assert ready, "Broker did not start"
        line = self.broker.stdout.readline()
        assert line and json.loads(line)=={"state":"broker-ready"}, line
        assert self.client("check")=={"state":"ready"}
        for port in (5098,5099):
            with socket.socket(socket.AF_INET,socket.SOCK_STREAM) as probe:
                probe.settimeout(1)
                assert probe.connect_ex(("127.0.0.1",port))!=0,"Broker inherited TCP listener"

    def stop(self, crash=False):
        if self.broker is None:
            return
        proc, self.broker = self.broker, None
        if proc.poll() is None:
            proc.kill() if crash else proc.terminate()
        out, err = proc.communicate(timeout=40)
        assert proc.returncode == (-9 if crash else 0), (out, err)

    def verify_transport(self):
        source = self.root / "source.bin"
        data = os.urandom(128 * 1024)
        source.write_bytes(data)
        source.chmod(0o644)
        digest = hashlib.sha256(data).hexdigest()
        expected = {"key": "sha256/" + digest, "sha256": digest, "bytes": len(data)}
        assert self.client("put", source, digest, len(data)) == expected
        target = self.store / digest[:2] / digest
        assert target.read_bytes() == data and target.stat().st_uid == os.getuid()
        assert stat.S_IMODE(target.stat().st_mode) == 0o400
        assert self.client("verify", digest, len(data)) == expected
        assert self.client("put", source, digest, len(data)) == expected
        self.client("put", source, "0"*64, len(data), expected=1)
        self.client("verify", digest, len(data)+1, expected=1)
        assert not (self.store / "00" / ("0"*64)).exists()
        # API UID has neither direct object access nor root write access.
        for args in (["test", "-r", str(target)], ["test", "-w", str(self.store)],
                     ["test", "-x", str(target.parent)],
                     ["test", "-w", str(self.socket_dir)]):
            assert subprocess.run(["sudo", "-n", "-u", USER, "--", *args]).returncode != 0
        p = subprocess.run(self.command("object", "verify", digest, len(data)),
                           capture_output=True, text=True, timeout=30)
        assert p.returncode == 1
        self.owner("blob-client", "check", expected=1)
        # Another broker cannot replace the first socket.
        self.owner("blob-broker", expected=1)
        assert self.client("check") == {"state": "ready"}
        # Reject a different root even with matching ownership and mode.
        wrong = self.root / "wrong"
        wrong.mkdir()
        subprocess.run(["sudo","-n","chgrp",self.client_env["LOCUS_OBJECT_SHARED_GID"],str(wrong)],check=True)
        wrong.chmod(0o750)
        self.client("check", expected=1, extra={"LOCUS_OBJECT_ROOT":str(wrong)})
        # Corrupt objects never pass a verified read.
        target.chmod(0o600)
        target.write_bytes(b"x"*len(data))
        target.chmod(0o400)
        self.client("verify", digest, len(data), expected=1)
        target.chmod(0o600)
        target.write_bytes(data)
        target.chmod(0o400)
        fd = os.open(self.store, os.O_RDONLY | os.O_DIRECTORY)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            self.client("put", source, digest, len(data), expected=1)
        finally:
            os.close(fd)
        # A separate UID's root flock survives loss of the broker. It is
        # the same kernel inode used by the scheduler's maintenance lease.
        script = ("import os,fcntl,sys; fd=os.open(sys.argv[1],os.O_RDONLY|os.O_DIRECTORY);"
                  "fcntl.flock(fd,fcntl.LOCK_SH); print('held',flush=True);sys.stdin.read()")
        lease = subprocess.Popen(["sudo","-n","-u",USER,"--","python3","-c",script,str(self.store)],
                                 stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True)
        try:
            assert lease.stdout.readline().strip()=="held"
            self.stop(crash=True)
            assert self.owner("object","inventory")["busy"]
            self.start()
            assert self.owner("object","inventory")["busy"]
        finally:
            lease.stdin.close()
            assert lease.wait(timeout=10)==0
        assert not self.owner("object","inventory")["busy"]
        assert self.client("verify",digest,len(data))==expected

    @contextlib.contextmanager
    def api(self, config, base):
        # Keep startup diagnostics, but avoid dumping arbitrary request logs
        # or the process environment. The file is private and disposable.
        with tempfile.TemporaryFile(mode="w+t",encoding="utf-8") as log:
            proc = subprocess.Popen(self.command("--urls", base, "--contentRoot", self.dll.parent, extra=config),
                                    cwd=self.dll.parent,stdout=log,stderr=subprocess.STDOUT)
            try:
                import urllib.request
                for _ in range(150):
                    if proc.poll() is not None:
                        raise AssertionError(f"Separated API exited during startup ({proc.returncode})")
                    try:
                        with urllib.request.urlopen(base+"/health/ready",timeout=1) as r:
                            assert r.status==200
                        break
                    except OSError:
                        time.sleep(.2)
                else:
                    raise AssertionError("Separated API not ready")
                yield
            except BaseException:
                log.seek(0)
                data=log.read(32768)
                # Synthetic fixture credentials only; never output config
                # values or raw connection strings from this process.
                for k,v in config.items():
                    if v and ("ConnectionStrings" in k or "Password" in k or "Secret" in k):
                        data=data.replace(v,"[redacted]")
                        for part in v.split(";"):
                            if part.lower().startswith("password="):
                                data=data.replace(part.split("=",1)[1],"[redacted]")
                print("Separated API diagnostics:",data,flush=True)
                raise
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(timeout=20)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.wait(timeout=10)


@contextlib.contextmanager
def boundary(dll, *, transport=True):
    # This is deliberately a real second system identity, not a chmod-only
    # fixture or a simulated permission error.
    subprocess.run(["sudo","-n","useradd","--system","--user-group",
                    "--no-create-home","--shell","/usr/sbin/nologin",USER],check=True)
    try:
        with tempfile.TemporaryDirectory(prefix="locus-broker-",dir="/tmp") as raw:
            root=Path(raw)
            root.chmod(0o755)
            try:
                fixture=Boundary(dll,root)
                try:
                    fixture.start()
                    if transport:
                        fixture.verify_transport()
                    yield fixture
                finally:
                    fixture.stop()
            finally:
                # The isolated UID owns its mode-0700 HOME. Remove it
                # with the same trusted fixture privilege used to create
                # it, before TemporaryDirectory cleans the runner's root.
                # This also handles partial initialization and test failure.
                subprocess.run(["sudo","-n","rm","-rf","--",str(root/"api-home")],
                               check=True,timeout=15)
    finally:
        subprocess.run(["sudo","-n","userdel",USER],check=True)


if __name__=="__main__":
    import sys
    with boundary(Path(sys.argv[1]).resolve()):
        pass
    print("Separate-UID object broker, integrity, lease and restart passed.")
