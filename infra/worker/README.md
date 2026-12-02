# Private Linux worker isolation

The worker command defaults to isolated Linux container execution. It
requires a trusted local rootful Docker daemon with support for
bind-recursive=disabled, cgroups resource limits and the default seccomp
and host security profiles. The operator is non-root but Docker access is
root-equivalent: do not give the HTTP API this permission, and do not
mount a daemon socket in the worker. Production scheduling/identity is
a separate gate.

Build on Ubuntu 24.04, matching the runtime image:

```sh
cmake -S . -B build-worker -DLOCUS_BUILD_APP=OFF -DCMAKE_BUILD_TYPE=Release
cmake --build build-worker --target locus_worker
mkdir -p build-worker/image
cp build-worker/locus_worker build-worker/image/
docker build -t locus-worker-dev -f infra/worker/Dockerfile build-worker/image
export LOCUS_WORKER_IMAGE="$(docker image inspect --format '{{.Id}}' locus-worker-dev)"
```

The adapter accepts an immutable local image ID only; it never pulls
at job execution time. The private development Dockerfile uses an Ubuntu
release tag and distro packages, not yet a reproducible production image.
Pin verified base/package digests, scan/sign the image and review its
runtime security profile before deployment.

For each inspection allocate a fresh private, dedicated tmpfs mount:

```sh
stage="$(mktemp -d)"
sudo mount -t tmpfs -o size=384m,nr_inodes=1024,nosuid,nodev,noexec,mode=0700,uid="$(id -u)",gid="$(id -g)" tmpfs "$stage"
# input is an operator-owned regular file outside stage
dotnet run --project server -- worker inspect /absolute/private/input.locuspack "$stage"
# Verify using the same stage, or a trusted immutable revision.
# After use, including failure:
sudo umount "$stage"
rmdir "$stage"
```

The operator must retain exclusive control of the source paths and stage,
without concurrent writers. The adapter rejects symbolic path components,
nested stage mounts, unbounded or nonempty inspection stages, and input
files inside the stage. It mounts only the input file (read-only) and
stage (writable for inspect, read-only for verify), not the repository,
credentials, database, object storage or host working directory. Mount
validation assumes a local daemon sharing the operator's mount namespace.

Each invocation creates a fresh container with one CPU quota, 768 MiB
RAM including swap limit, 32 PIDs, 64 open files, 256 MiB max file size,
no core dumps, no network, no IPC sharing, all capabilities dropped,
no-new-privileges, non-root operator UID/GID, read-only root and no
persistent container logging. Inspection stage is capped at 384 MiB and
1024 inodes (part of memory pressure); tune budgets against dense charts.
The 60-second process budget includes container startup. Cleanup has a
separate 10-second budget. A daemon failure can leave an orphan; the
operator must reconcile containers labeled org.locus.worker=1 after
recovery. Do not run a broad reaper while live jobs are active. The private durable
publication and replay schedulers share one execution gate and refuse to claim or recover work if any labeled
container remains, and keeps a persistent running slot after an unexpected
failure. Do not run direct worker commands concurrently with it on its host.
See [server queue setup](../../server/README.md#private-durable-publication-queue).

This is defense in depth, not a proof against kernel/container escapes.
Aggregate admission/concurrency quotas, dedicated worker host, hardened
production runtime and durable staging are still required. Media decoder
isolation is implemented below. Strict typed output validation is implemented in the server adapter. Explicit trusted-local mode
is for private, already trusted inputs only; never use it for uploads.


## Separate media decoder

```sh
docker build -t locus-media-dev -f infra/worker/media.Dockerfile .
export LOCUS_MEDIA_IMAGE="$(docker image inspect --format '{{.Id}}' locus-media-dev)"
dotnet run --project server -- worker media /private/stage/music.wav EXPECTED_SHA256
```

The separate image receives only one read-only file and the format selected
by the trusted adapter from its extension. It uses the same container
resource limits and cannot write a staging directory. No direct mode.
Only WAV (ordinary RIFF PCM 8/16/24/32-bit integer or float32), MP3, Ogg Vorbis (single complete logical stream),
PNG and JPEG are accepted by this initial online policy; audio must have
one stream, one or two channels and a constant sample rate 8–192 kHz.
MP3 with additional embedded picture streams is currently rejected.
Images must decode a single frame, each axis at most 8192 and total
pixels at most 33,554,432. Decoder errors, corrupt packets/frames and
resource exhaustion fail closed. Decode counts emitted sample frames,
not a duration tag, and the server binds the result to the expected
SHA-256 and exact bytes. No decoded PCM or images leave the container.

These checks do not certify every unused byte or prove compatibility
with raylib's desktop decoders. MP3 delay/padding and rounding parity,
and production image pinning remain release gates. Complete chart-duration
validation against decoded samples is implemented by worker prepare/store and
publish-map. The trusted operator owns immutable input; hashing before
and after does not protect against concurrent adversarial replacement.

### Supervisor recovery

Run `queues run STAGE INPUT` only on the dedicated single scheduler host with
the configured private directories. It checks for labeled containers and
locks both workspace directory inodes before recovery. Interrupted flat files
are removed only after validating their type, ownership and bounds; a running
claim is then queued again (at most three runs) or marked terminal. Unexpected
input names, links, nested files, and any remaining labeled container stop the
supervisor. Inspect the host and remove confirmed orphan containers before
restarting. `queues reconcile STAGE INPUT` performs one recovery pass without
claiming a new job. This does not release HTTP upload reservations.

`queues run` also checks interrupted HTTP upload reservations between jobs.
`queues reconcile-ingress STAGE INPUT` returns `busy: true` rather than
changing state if any HTTP writer owns the shared object-root lock. Recovery
preserves the declared digest and consumed upload run and requires a fresh
body retry; it cannot infer a successful upload from an existing object.

## Rootless daemon option for a controlled pilot

The existing rootful adapter is retained for the disposable CI/dev stand.
For a dedicated non-root account, LOCUS_WORKER_DAEMON=rootless selects
only /run/user/<effective-uid>/docker.sock. It rejects rootful socket
write access and unknown daemon mode; there is no fallback to rootful
Docker or inherited Docker contexts. The runtime directory/socket must
belong to the service account. Docker info must report rootless mode,
builtin seccomp, systemd cgroup v2, and delegated memory, swap, CPU and
PID limits. Do not ignore cgroup delegation errors or relax resource
flags. Install/configure rootless Docker using the supported host's
documentation; ensure the service user has no sudo or rootful Docker
group. See https://docs.docker.com/engine/security/rootless/tips/ and
https://docs.docker.com/engine/security/rootless/uid-gid-mapping/ .

Rootless container UID 0 maps to the unprivileged daemon owner, enabling
the same owner-only host bind stage. It is not host root; cap-drop ALL,
no-new-privileges, no network/IPC, read-only root, mount restrictions
and all existing resource limits still apply. Use the rootless daemon
to build/import the immutable worker and media image IDs; the rootful
dev stand helper is not a rootless installer. Stage must be visible in
that daemon's mount namespace. Before taking a job, run:

    LOCUS_WORKER_DAEMON=rootless dotnet Locus.Server.dll worker host-check

The probe checks the daemon contract and absence of labeled orphan
containers; then run the full real-worker smoke, including scratch,
media, cleanup, timeout and quota checks under that daemon and record
actual cgroup enforcement. CI currently checks the rootful path and
rootless refusal on a rootful-capable user, not successful rootless
execution. Do not enable public uploads on this evidence alone.
The private same-UID stand still shares game-data trust. For a
separate API UID, provision the Unix object broker described in
../release/README.md. Rootless real-host acceptance and system
permissions must still be verified.

A scheduler database binds the selected daemon profile (schema 37);
automatic recovery rejects a different profile before touching scratch
or running claims. To change it, follow the explicit offline rebind
procedure in server/README.md after reconciling and stopping the old
daemon. Direct worker commands are outside the scheduler's durable
claim contract; never run them concurrently on the scheduler workspace.
