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
- Keep the API out of the Docker daemon trust boundary. Use the separate
  object broker and different service UIDs described below, not the
  same-UID private stand. Verify cross-service access and rootless worker
  isolation on the selected host before enabling public writes.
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

    python3 ../LOCUS/tools/verify_candidate.py LOCUS-windows-x64.manifest.json LOCUS-windows-x64.zip --commit FULL_COMMIT --version X.Y.Z --offline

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
privacy requests, capabilities or existing moderation audit rows. It may
append publication-reset audit events. The API can append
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
Both service roles still have broad DML on some game tables. Verified
scores are insert-only for the scheduler and approval-column-only for the
API; neither may delete them. Recalculation state is operator-only and
visibility/removal audit is append-only for both. This is a partial separation, not a row-level game-data or
OS identity/storage boundary. CI checks actual PostgreSQL denials, rejects
wrong runtime profiles and processes a real isolated publication under
the scheduler login.

## Dedicated object volume

Provision a separately mounted durable ext4 or XFS filesystem for
LOCUS_OBJECT_ROOT. Its mount root must be owned by the scheduler/storage UID, mode
0750 for the separated broker profile (0700 for the private stand), with rw,nosuid,nodev,noexec; no lost+found or other non-store content,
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
rootless runtime on the selected host before use. Use the separate object broker profile for API/scheduler filesystem isolation.

Schema 37 fences rootful/rootless profile changes in the scheduler DB
binding. A new rootless pilot should use a fresh database and workspace;
for an existing deployment, reconcile the previous profile completely,
stop its daemon and workers, verify the new workspace, and use the explicit
offline rebind command documented in server/README.md. Never switch daemon
profiles after a crash to bypass orphan reconciliation.

## Separate API and object-storage OS identities

Create distinct unprivileged API and scheduler accounts and a dedicated
shared group containing the API account. Neither account may use sudo;
the API must not belong to Docker or other privileged groups. The
scheduler/storage owner runs the rootless worker daemon and the broker.
Provision an absolute canonical object mount root, owned by that owner
UID and shared GID, mode 0750. All existing shards and the allocation
directory must stay owner-only 0700, committed objects 0400. Provision a
separate canonical socket directory owned by the same UID and shared GID,
mode 2750 (setgid), with a short absolute path to blob.sock. Parent paths
must be traversable by the intended identities, not writable by the API.
Keep scheduler scratch, database credentials and Docker runtime directory
private; only the broker socket is shared. Never share other service files
via this group.

Configure LOCUS_OBJECT_ROOT and LOCUS_OBJECT_SHARED_GID for all three
processes. Set LOCUS_OBJECT_VOLUME_MAX_BYTES and LOCUS_OBJECT_RESERVE_BYTES
for scheduler and broker to the same approved storage policy. The broker
and API receive LOCUS_OBJECT_BROKER_SOCKET; the API additionally receives
LOCUS_OBJECT_OWNER_UID and Deployment__SeparatedObjectStore=true.
Give the broker no DB connection, JWT, TLS or Docker credentials.
Start `dotnet Locus.Server.dll blob-broker` under the scheduler/storage
owner, then check `dotnet Locus.Server.dll blob-client check` under the
API UID with the API storage configuration. Start the scheduler and API
with their distinct database credentials and existing separated-role guard.

Only a local HTTP/1 Unix-domain socket listener is created. The socket is
0660 and the broker accepts only bounded immutable PUT and verified GET;
the API never opens a shard for data or receives a writable object handle.
The API independently holds the same kernel directory flock from SQL
reservation to finalization, even if the broker crashes. Root device/inode
identity is checked on each broker request. A replacement mount requires
stopping all processes; do not hot-swap it. The shared group is trusted
for admission and reads, not arbitrary filesystem modification. This is
not isolation between the broker and scheduler (same storage-owner UID),
nor a guarantee against denial of service or compromised API game-table DML.
Verify that no alternate Docker socket, ACL, sudo rule or credential
grants the API access. The startup guard checks the usual daemon sockets.

The explicit separated deployment requires a successful broker probe
before startup; readiness becomes 503 during broker outages while
liveness and non-storage API routes remain available. No public socket
or fail-open direct-storage fallback is provided.

Drain/stop API, scheduler and broker before migration, backup, changing
UID/GID, or mount maintenance. The private stand backup tool remains for its original 0700-root layout.
For the separated profile use the offline procedure below.
The private dev stand stays unchanged and must remain off the Internet.
CI exercises distinct Linux UIDs and actual authenticated ingress/delivery;
successful rootless-host operation and deployment acceptance still need
the selected host.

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

## Systemd deployment units

The versioned templates in systemd/ target Ubuntu 24.04 or an equivalent
systemd Linux host. They assume an operator-installed, root-owned immutable
backend publish directory at /opt/locus/current, dedicated locus-storage
and locus-api users, locus-object group, /var/lib/locus/{objects,stage,input}
with the documented mount/owner modes, and a working persistent rootless
Docker user service for locus-storage. Provision the group/UIDs and mount
first; do not run the app as root. The scheduler and broker deliberately
avoid service-manager mount namespace remapping of the validated worker
and object volumes. The API has a read-only filesystem sandbox and private
temporary/device namespaces. No service is granted Linux capabilities.

Copy the three .service files and locus-online.target into
/etc/systemd/system, install locus.conf under /etc/tmpfiles.d, and copy
the .env.example files to /etc/locus/{storage,scheduler,api}.env (root-owned
0600), supplying actual IDs, limits, secrets and pinned image IDs.
The API uses the local loopback upstream; terminate external HTTPS at a
trusted separately configured edge. Never expose port 5080 externally.
Storage.env intentionally has no DB credentials. Keep the environment
files private and don't copy them to release artifacts; the storage-owner
UID still trusts the scheduler and broker as documented.

    sudo systemd-tmpfiles --create /etc/tmpfiles.d/locus.conf
    sudo systemctl daemon-reload
    sudo systemctl start locus-online.target
    systemctl status locus-blob-broker locus-scheduler locus-api

All services use native systemd READY=1, after broker socket validation,
scheduler reconciliation, or API startup checks/listener start. Start
failure restarts are rate-limited with a start-burst ceiling. API readiness separately checks
DB and broker; check each unit plus /health/ready before opening traffic.
Stop the entire target before migration/backup/mount maintenance:
`sudo systemctl stop locus-online.target`. Ordering drains API first,
scheduler second, broker last. API and broker have four-minute graceful
host shutdown and five-minute service stop budget; scheduler has ten
minutes. A forced kill still requires the existing recovery path. Rootless
Docker is independently managed; stop/reconcile it before daemon/mount
changes. These are templates and static/notification tests, not evidence
that the selected host, proxy or backup is already accepted.

### Scheduled private metrics

The optional locus-metrics.service/timer publish an atomic
/var/lib/locus/metrics/locus.prom every 30 seconds. Create a dedicated
locus-metrics group for the read-only collector (not the API user),
install the two units alongside the others and copy
infra/release/publish_metrics.py into the root-owned deployment at
/opt/locus/current/ops/publish_metrics.py. Install locus-metrics.conf in /etc/tmpfiles.d and run systemd-tmpfiles
--create /etc/tmpfiles.d/locus-metrics.conf; it creates the storage-owned
2750 metrics directory. Start the timer explicitly
after starting locus-online.target; stop it and the metrics service
before backup/migration. The collector gets group read/traverse only.
The exporter keeps the previous sample on probe failure, and alerts
must also check sample age. No public Prometheus listener is added.

## Separated offline backup and restore

Run as the storage owner; never as the API account. Stop the entire
locus-online.target, metrics timer/service, provider and any other
writers. Reconcile all worker containers and running claims before
backup. Capture the provider's consistent offline state in a private
0600 identity.tar (regular files/directories only, no links), using its
documented backup procedure. Record its exact image/version. Keep the
backup parent owner-only 0700 on a different capacity budget from the
object volume. Keep libpq owner/backup credentials in a private service
or password file/environment, not argv. Ensure they select the same
game database as the trusted operator connection; run object
reference-audit and require no missing/mismatched required references
before the snapshot. No automatic provider stop or identity export
is implied.

    python3 infra/release/separated_backup.py create --offline --objects /var/lib/locus/objects --destination /private/backups/new --identity-tar /private/provider/identity.tar --commit FULL_COMMIT --identity-version PINNED_PROVIDER_VERSION

The command checks the 0750 storage owner/group, holds an exclusive kernel
root lock, checks for other PostgreSQL client backends before/after
capture, invokes pg_dump and pg_restore --list, and packages every
committed/quarantined object in the existing verified TAR layout. Pending
scratch bytes are omitted. The separate manifest binds the game commit,
provider identity, PostgreSQL server version and all three file digests. It is not a signature and
the operator must guarantee offline quiescence (the SQL probe does not
prevent new clients from connecting). Store an encrypted off-host copy
and test it independently.

    python3 infra/release/separated_backup.py verify /private/backups/new
    python3 infra/release/separated_backup.py restore-objects /private/backups/new --offline --objects /var/lib/locus/objects --commit FULL_COMMIT

Restore only to a fresh, empty provisioned mount with the destination
host's correct UID/GID, while all services are stopped. Object contents
are rehashed and synced, shards remain 0700, files 0400. If interrupted,
the .restore-incomplete marker prevents backend startup; discard the
failed fresh volume offline and retry, never remove the marker to
pretend completion. Restore the verified postgres.dump to a separate
empty database with the matching PostgreSQL version (pg_restore
--no-owner --no-privileges --exit-on-error --single-transaction), reapply restricted
runtime grants and restore the identity snapshot using the matching
provider's procedure. Re-provision secrets/TLS and identities from the
trusted host configuration, not from an unverified archive. Run
reference-audit again and exercise sign-in/download/verification/ranking
before opening traffic. Provider-specific backup and whole-host
RPO/RTO acceptance still depend on the selected deployment.

Runtime map permissions: publication archives/file inventories and
difficulty identities are read-only to API. Scheduler may append them
and set thumbnails; original revision gameplay/audio/digest fields cannot
be updated by either service. API set changes are limited to visibility,
scheduler set changes to publication metadata. Neither can delete these
records; operator maintenance requires separate credentials.

The broker uses an empty ASP.NET host with explicit routing and Kestrel
core, and verifies its single Unix listener before signaling readiness.
It does not load API environment/JSON endpoint configuration.

Account and reports: the API may create new player/identity rows for
invitation redemption but cannot rebind or delete existing identities,
alter account epoch/creation time or rename players via raw DML.
Capabilities are granted/revoked (not rewritten), reports can transition
state but not rewrite submitted evidence, and attempt tombstones are
append-only. Worker role cannot access reports. Account and capability
checks lock the player first and re-read the binding and grants in a
fresh statement; trusted operator identity unlink/rebind must run
offline or lock that player exclusively before touching the binding.

Use pg_dump and pg_restore from the same PostgreSQL major as the source
database (the backup tool rejects a mismatch before capture). Verification
uses a matching pg_restore, including catalog parsing. On CI the real dump
and restore use the already-pulled PostgreSQL 17 image instead of the
runner's potentially older default client.

## Public HTTPS edge (Nginx 1.24+)

The generated configuration is an http-context include for a dedicated
Nginx instance. It binds IPv4 HTTP/HTTPS ports 80/443, redirects only the
two configured hostnames, rejects other TLS SNI and hosts, and proxies
only the documented API, health, realm login/account/OIDC and resource
paths. Keycloak master realm, /admin, metrics and other paths stay
unreachable through this public ingress. No public admin proxy is created.
Configure IPv6 explicitly if publishing AAAA records; test both networks.

Provision valid certificates first (the template uses
/etc/letsencrypt/live/HOST/{fullchain.pem,privkey.pem}, e.g. via your
operator's DNS validation workflow). Do not use CI certificates or
disable verification. Keep Nginx's global configuration free of arbitrary
trusted real-IP sources and other public virtual hosts. Replace the
distribution default site on a dedicated host; do not overwrite unrelated
sites. Generate, inspect, validate and reload as the operator:

    python3 infra/release/render_edge.py --api https://api.example.net --issuer https://identity.example.net/realms/locus > locus-edge.conf
    # Install as an http-context include, e.g. /etc/nginx/conf.d/locus-edge.conf
    sudo nginx -t
    sudo systemctl reload nginx

API upstream must bind 127.0.0.1:5080 and identity 127.0.0.1:5081 only.
Keycloak needs production hostname and trusted proxy headers, no direct
public port; use separately restricted admin access. The edge replaces
forwarded headers instead of accepting arbitrary client values. It has
bounded connections, header/body budgets, per-IP admission limits and
streaming proxying for 320 MiB API objects; identity bodies are limited to
1 MiB. Access logs omit path, query, credentials and client IP. Restrict
error-log access and retention (third-party diagnostic logs still need
review). Rate limits are initial beta defaults; validate NAT fairness and
load on the chosen host. Do not layer a CDN or upstream proxy without
revisiting trusted address configuration.

CI runs a real Nginx listener with trusted fixture TLS and checks route
allowlists, traversal rejection, cross-SNI host rejection, forwarded-header
replacement, body limits, redirects and absence of secrets in access logs.
External DNS, certificates, firewall, Keycloak production configuration,
authenticated end-to-end traffic and real host acceptance remain separate.

## Production identity provider (invite-only)

The separate identity/ production composition uses an optimized, pinned
Keycloak image and its own PostgreSQL database and login. The private
development stand remains unchanged. Build the image, inspect the ID and
review vendor security updates before deployment:

    docker build -t locus-identity:26.8.2 infra/release/identity
    docker image inspect --format '{{.Id}}' locus-identity:26.8.2

Set LOCUS_IDENTITY_IMAGE to that local sha256 image ID and keep the
provider environment in an operator-owned private 0600 file outside the
repository. Set LOCUS_IDENTITY_ORIGIN to the exact public identity HTTPS
origin (without /realms/locus), LOCUS_IDENTITY_PROXY_ADDRESS to the actual
single trusted private proxy peer as observed by the container (never
0.0.0.0/0 or an untrusted subnet), and LOCUS_IDENTITY_DB_URL,
LOCUS_IDENTITY_DB_USER, LOCUS_IDENTITY_DB_PASSWORD to a dedicated reachable
PostgreSQL database/role. Use verified DB TLS when the DB is off-host.
The identity role must never have access to the game database. Verify
the selected bridge and database firewall; the only published port is
127.0.0.1:5081. Do not publish the management port 9000. The Docker daemon
administrator can inspect container secrets and must be trusted.

For first installation only, create a private 0700 import directory and
a 0600 smtp.json containing exactly host, port (465 or 587), from, user,
password. Use actual authenticated TLS SMTP credentials, not fixture
values. Generate a new import with:

    python3 infra/release/render_identity.py --api https://api.example.net --issuer https://identity.example.net/realms/locus --smtp /private/smtp.json --output /private/locus-realm.json

The generator preserves the native public client, mandatory S256,
immutable subject mapper, 120s access tokens and one-use refresh
rotation; replaces the API audience; requires email verification;
enables recovery; keeps self-registration disabled. The import contains
SMTP credentials: keep it private, give only the provider read access
(e.g. its UID 1000), and delete the import after bootstrap. Never commit
it, publish it, or use it to overwrite an existing realm.

For a fresh empty provider DB only, add compose.bootstrap.yaml to the
base compose.yaml, set LOCUS_IDENTITY_REALM_FILE to the import and supply
temporary LOCUS_IDENTITY_BOOTSTRAP_USER/PASSWORD privately. Use a unique
Compose project and the private environment file. After the first
successful startup, create and verify a permanent restricted admin
account with MFA through a private admin channel, remove the temporary
admin, and recreate the container using only compose.yaml. Existing
realms are not updated by import; changes require reviewed provider
administration. Never use down -v for production. The base composition
has no import mount or bootstrap credentials and uses --optimized,
loopback HTTP behind Nginx, bounded resources and an internal readiness
probe that includes DB health. Actual SMTP verification/recovery,
private admin access, provider storage and host backup remain acceptance
tasks. See Keycloak's production, container and reverse-proxy guides.

## Immutable Linux backend candidate

A successful full backend CI packages a framework-dependent linux-x64
.NET 10 publish, with its compiled migration schema version, exact
assembly commit, bounded ZIP inventory and SHA-256 manifest. The archive
includes only runtime assemblies/config metadata and the monitoring
helper, not provider/server secrets, symbols or host configuration.
Download the artifact from a trusted CI run, independently choose the
expected full commit and schema, and verify without executing its binary:

    python3 infra/release/backend_candidate.py verify LOCUS-backend-linux-x64.manifest.json LOCUS-backend-linux-x64.zip --commit FULL_COMMIT --schema 37

For deployment, provision /opt/locus/releases as a root-owned
non-group-writable directory and stage into a new commit-named directory:

    sudo python3 infra/release/backend_candidate.py stage LOCUS-backend-linux-x64.manifest.json LOCUS-backend-linux-x64.zip --commit FULL_COMMIT --schema 37 --destination /opt/locus/releases/FULL_COMMIT

Staging validates paths/types/budgets, rehashes the same archive descriptor,
extracts regular files only, fsyncs and atomically publishes without
overwriting an existing release. Files/directories are immutable to the
service accounts (0444/0555). No service is activated by this command.
Use the trusted operator's existing offline backup/migration procedure,
then atomically switch /opt/locus/current to the selected verified
directory while the service target is stopped. Keep worker/media image
IDs, provider version, environment files and DB migration identity in
the deployment record; the backend ZIP does not contain those images.
Do not rollback across an incompatible DB/schema or scoring/protocol
change: a same-schema rollback is an explicit operator decision after
review; otherwise restore the verified matching backup. A manifest is
not a signature, malware scan or permission to expose the service.

### Alert evaluation and delivery

Install node_exporter with its textfile directory set to
/var/lib/locus/metrics and grant it the dedicated locus-metrics group,
not the storage group or scheduler DB credentials. Keep the collector
and Prometheus on loopback or a private authenticated monitoring network;
do not add them to the public edge. Scrape the host under job locus-host
at 30-second intervals. Load monitoring/locus.rules.yml as a Prometheus
rule file. It distinguishes missing/failed collectors, stale/future
snapshots, fresh operational breaches and textfile parse errors. The
rule tests cover these states independently using promtool; no live
secrets or addresses are included. The initial stale budget is 120s
and evaluation is 30s. Route critical/warning alerts through a private
Alertmanager receiver approved by the operator. During acceptance stop
the metrics timer, observe the stale alert at that receiver, restart
the timer and observe recovery; then exercise an actual capacity or
queue-age breach on a disposable stand. A healthy local metric is not
evidence that a notification reached a person.

### Production Keycloak database snapshot

For the PostgreSQL-backed production provider, use the actual identity
database, not realm JSON export or the disposable embedded data volume.
Stop Keycloak and all game writers first. Select the dedicated provider
database through trusted libpq environment/service/password settings
with matching PostgreSQL client tools. From a private owner-only 0700
snapshot directory:

    python3 infra/release/identity_db_snapshot.py capture /private/snapshot/identity.tar --provider-image sha256:FULL_IMAGE_ID --offline

This produces an owner-only archive of a custom PostgreSQL dump with
provider image ID, DB version, realm/user counts and digest. It refuses
the game schema, missing locus realm, connected clients and existing
destination. Pass the resulting identity.tar to separated_backup.py
create with the same --identity-version sha256:FULL_IMAGE_ID; the
production profile verifies the typed snapshot before capture. Keep all
writers stopped until the common bundle is sealed. Use different libpq
credentials for game and identity operations. The dump contains private
identity data, including credentials/key material; encrypt off-host
backups and limit operator access. It does not include host secret files.

On restore, verify the outer backup first, select a new empty dedicated
identity database (same PostgreSQL major) and use:

    python3 infra/release/identity_db_snapshot.py restore /private/backups/new/identity.tar --provider-image sha256:FULL_IMAGE_ID --offline

Restore is transactional and refuses existing database objects. It
compares persisted realm/user counts and preserves subject IDs; a failed
post-restore check means the disposable database must not be activated.
Use the exact provider image and re-provision provider/edge secrets.
CI covers real PostgreSQL capture/restore with representative realm and
user tables; actual Keycloak login, signing key and game identity
continuity after a complete fresh-host restore remain acceptance.

Production API units require a signed boolean email_verified claim for
active-player operations and invitation redemption, and reject access
tokens with an issued-at/expiry lifetime over 120 seconds (existing
30-second clock skew remains). The generated realm maps only the
verification flag, not the address, into the player token. Signed-account
privacy/status still work for unverified or suspended linked users.
The disposable stand leaves these optional guards off. Provider session
revocation stops refresh immediately, while already issued access JWTs
remain bounded by expiration plus clock skew (at most about 150 seconds);
LOCUS account suspension/unlink denies the next active authorization
without waiting for expiry. No per-request provider introspection or
immediate individual-session access-token revocation is promised.

The production identity integration fixture builds the actual optimized
provider image, creates a separate database/login and bridge, imports
a generated verified-email realm, and tests browser PKCE, game invitation
redemption, production JWT bounds and refresh revocation through the
real TLS Nginx edge. It recreates the provider without the bootstrap
overlay and checks persisted user IDs, signing keys and health. All
accounts/certificates are disposable, listeners are loopback-only, and
SMTP delivery is intentionally not simulated as real email acceptance.

### Approved account retirement (offline operator step)

An account deletion request is not permission for automated content or
evidence destruction. Verify the requester and record the disposition
under the approved retention/erasure policy. Export data first if
required. Disable/delete the provider account and revoke its sessions
through private Keycloak administration; stop the game services and
reconcile interrupted claims. With the trusted operator DB connection:

    dotnet Locus.Server.dll privacy retire REQUEST_UUID --offline --provider-disabled

The explicit switches attest those external actions. The command refuses
other connected game clients and live/interrupted claims for the owner.
It serializes on the global/player locks, revokes capabilities, closes
unstarted jobs, disables the player, replaces its handle with a unique
nonregistrable pseudonym, removes identity and invitation bindings, and
refreshes ranking in one transaction. Retry is idempotent while the
request is pending. A retired/unlinked account cannot be reinstated by
routine moderation. It is not complete erasure: immutable content,
replays, audit, other embedded personal data and backups need their own
review/disposition. Do not reissue an invitation for a retired provider
subject. Deliver the final outcome through the approved private support
channel, then use privacy resolve REQUEST_UUID fulfilled (or declined
if appropriate). The command never sends email or marks fulfillment
automatically. Never use live accounts for destructive acceptance.

Use [the integrated acceptance checklist](../../docs/ACCEPTANCE.md) to
record one candidate's complete Windows, W7–W12 and deployment results.

Offline database guards count all other backend PIDs in the selected
database, not backend_type (which may be hidden from restricted roles).
A concurrent maintenance backend also prevents capture/retirement;
retry only after it has finished. The check is conservative, not a
substitute for stopping services and preventing reconnection.
