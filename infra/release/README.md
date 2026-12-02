# Controlled beta deployment acceptance

This directory contains deployment verification, not an Internet-facing
installer. The existing infra/dev stand is disposable and must stay
private. Choose the supported host, domain, jurisdiction, backup policy
and operator before exposing any service.

## External preflight

From an independent client network, with the normal OS trust store:

```sh
python3 infra/release/preflight.py \
  --issuer https://identity.example.net/realms/locus \
  --api https://api.example.net --schema 37 --mode read-only
```

Replace the example domains and expected schema with the actual deployment.
The probe verifies public DNS, direct HTTPS and certificate trust without
redirects or environment proxies, exact Keycloak issuer/PKCE endpoints,
public signing keys, schema readiness, one bounded public catalog page,
anonymous denial of private/account/moderation routes, read-only gate and
denial of public Keycloak admin paths. It sends no player credentials.
Use --private for a private DNS/loopback pilot; TLS verification is unchanged.
The private mode deliberately does not assert public DNS or admin isolation.

The external probe is not a security audit: it does not prove that every
admin route is inaccessible, every proxy path is canonical, storage and
worker permissions are safe, or authenticated play works. It must run from
the intended external client network after every deployment change.
Use independent authenticated two-account acceptance as well.

## Before exposing the pilot

- Use separate identity/API origins with publicly trusted TLS, private
  PostgreSQL and worker networks, firewall-denied admin access, and a
  reverse proxy with bounded connections, request sizes and bandwidth.
- Keep the API out of the Docker daemon trust boundary. The current
  single-host storage implementation requires its object-root owner UID;
  do not treat same-UID API and rootful-Docker scheduler as a production
  isolation boundary. Separate runtime security/credentials and verify
  cross-service access on the chosen host before enabling public writes.
- Provision dedicated capacity, quotas and backup/restore; keep all secret
  material off the release artifact. Build the Windows client with the
  trusted CMake origin pair for this deployment.
- Keep Registration__InvitesEnabled and Publication__HttpEnabled off
  until approved. Maintenance__ReadOnly=true allows preflight without
  mutation admission. Stop both API and scheduler for schema migration
  and offline backup; read-only HTTP is not enough.
- Approve legal/content/privacy/support and recovery processes before
  inviting real users. No public deployment is performed by this probe.

## Windows distribution candidate

Ordinary Windows CI builds offline; manual workflow dispatch can select the
two trusted release origins. The executable's `--version` reports its
version and compiled public origins. The CI candidate contains the exact
tested ZIP and a manifest (commit, version, origins, byte length, SHA-256).
No signing key, automatic tag, GitHub Release or public publishing action
is added. Verify the manifest and ZIP downloaded from the trusted CI run before
extracting or publishing. Supply the expected commit/version independently
of the manifest, and either the expected deployment origins or --offline:

    python3 infra/release/verify_candidate.py LOCUS-windows-x64.manifest.json LOCUS-windows-x64.zip --commit FULL_COMMIT --version X.Y.Z --offline

For an online candidate replace --offline with --issuer and --api using
the approved HTTPS deployment values. The verifier checks exact identity,
streamed size/SHA-256, required package files and unambiguous Windows ZIP
paths without extracting or executing the archive. This is not a digital
signature or malware scan; trust the CI run and keep the downloaded files
unchanged. Windows CI verifies its exact distribution ZIP before upload.

The package includes the original project license/creator notice, direct
dependency notices and a separate SoundTouch DLL with full pinned source
and the actual CMake target recipe. CI builds a replacement DLL from the
unpacked source kit and checks that the executable loads it. This is not a
claim that the artifact satisfies all license obligations; transitive
notices and a legal review remain required. Do not equate source-pinned
rebuilds with byte-identical reproducibility.

## Separate database runtime credentials

In the dedicated LOCUS database, migrate as the schema owner using a
credential that is never placed in the API/scheduler environment. Create
individual unprivileged LOGIN roles (for example locus_api and
locus_scheduler) via your private database administration process; no
memberships, database ownership, elevated flags or objects owned by
those roles. Set unique passwords interactively through psql's password
command or your secrets system. As the database/schema owner, apply
`runtime-role.sql` once for each login after migration:

    psql -X -v ON_ERROR_STOP=1 -v runtime_role=locus_api -v runtime_profile=api -f infra/release/runtime-role.sql
    psql -X -v ON_ERROR_STOP=1 -v runtime_role=locus_scheduler -v runtime_profile=scheduler -f infra/release/runtime-role.sql

This revokes PUBLIC schema-creation/temp privileges in the dedicated DB,
grants current game table DML and sequence usage, read-only views and
migration checksums, and no schema DDL, ownership or TRUNCATE. No default
grants: reapply after migrating, while API and scheduler are stopped.
Set Deployment__SeparatedDatabaseRoles=true in both services, with their
respective ConnectionStrings__Locus credentials. This implies the
restricted database startup check. The HTTP process cannot access the
daemon binding; the scheduler may only read it and update its mode.
The scheduler cannot read or write private identity bindings, invitations,
privacy requests, capabilities or moderation audit. The API can append
but cannot rewrite/delete existing moderation audit rows, and can redeem
but not issue/revoke/delete invitations. Privacy requests can only be
inserted as new pending receipts, with completion reserved for the trusted
operator. Startup rejects swapped
or combined roles and unexpected effective column privileges, including
column-only migration ledger writes and privilege grant options.

The combined profile (the script default) exists for the private test
stand and trusted local operator commands, not for separated deployment.
Use separate trusted operator credentials for administrative commands,
never put the schema owner or combined credential in service environments.
Both service roles still have broad game-table DML needed by the current
application. This is a partial separation, not a row-level game-data or
OS identity/storage boundary. CI checks actual PostgreSQL denials, rejects
wrong runtime profiles and processes a real isolated publication under
the scheduler login.

## Dedicated object volume

Provision a separately mounted durable ext4 or XFS filesystem for
LOCUS_OBJECT_ROOT. Its mount root must be owned by the service UID, mode
0700, with rw,nosuid,nodev,noexec; no lost+found or other non-store content,
bind aliases or nested mounts. Set LOCUS_OBJECT_VOLUME_MAX_BYTES to the
approved physical byte ceiling in both runtime environments. The server
fails closed if the actual filesystem exceeds it, is a directory on the
host's main filesystem, has aliases or unsafe mount flags, or cannot hold
one maximum object beyond LOCUS_OBJECT_RESERVE_BYTES.

The kernel capacity, allocation gate and fallocate reservations account
for actual pending/committed/quarantined blocks, not just logical job
bytes. No per-request inventory scan. This is a whole-volume limit, not
a quota on a subdirectory or a cloud storage implementation. Do not mount
other service data on it. Stage remains separately bounded tmpfs and
the single scheduler input remains separately owned and limited to one
maximum blob. Verify total host memory/disk budgets for those paths and
database/backup volumes too. Unmounting/replacing a live service mount
is outside the contract: stop both services before volume maintenance.

CI uses a disposable real ext4 image and tests physical exhaustion,
dedup under low capacity, recovery after releasing extents, nonmount
rejection and rejection of an aliased mount.

An opt-in rootless worker daemon adapter is available for a controlled
pilot (see ../worker/README.md). It requires a dedicated non-root account
without rootful socket write access and verified cgroup v2 delegation;
the private dev stand continues using rootful Docker. Validate the
rootless runtime on the selected host before use. This does not yet
separate same-UID game-data access between API and scheduler.

Schema 37 fences rootful/rootless profile changes in the scheduler DB
binding. A new rootless pilot should use a fresh database and workspace;
for an existing deployment, reconcile the previous profile completely,
stop its daemon and workers, verify the new workspace, and use the explicit
offline rebind command documented in server/README.md. Never switch daemon
profiles after a crash to bypass orphan reconciliation.

## Private monitoring export

The existing local queues check retains exit code 2 for breached
thresholds. For a Prometheus-compatible node-exporter textfile collector,
use the same private operator environment to run
`dotnet Locus.Server.dll queues metrics` every 30–60 seconds. It returns 0
for a valid snapshot even if alerts are active; a probe failure returns
nonzero. Write stdout to a temporary file in the collector directory and
atomically rename it to locus.prom only on success. Never publish a partial
file. Keep the collector and metrics private; use a read-only exporter user.

Alert on locus_operational_ok == 0, on absent metrics, or when
time() - locus_operational_snapshot_timestamp_seconds > 120.
locus_operational_alerts identifies the bounded alert codes. Queue gauges
have fixed kind/state labels and missing oldest timestamps are omitted,
not zero. Ranking age is diagnostic, not automatically a failure on an
idle service. This does not install an exporter, an alert manager or
external notification routes; configure and exercise those on the host.
