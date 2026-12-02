# First private online playtest (Windows client + Linux backend)

The current Windows game can already be played offline. This guide starts
an **isolated, invite-only development stand** for native sign-in, catalog,
download, gameplay, replay upload and verified results. No production server
or public account registration is provided. The stand is not a security
boundary between API and scheduler when both run under the same UID; use
only your own trusted test inputs. Never expose these ports to the Internet.

The single active development checklist is [W7 onward in the roadmap](https://github.com/vaphe1ka/LOCUS/blob/main/docs/ROADMAP.md).
This guide is the procedure for private testing, not a second roadmap.

## Quick start (recommended for a new disposable stand)

After installing the prerequisites below, run from the Linux checkout:

```sh
bash infra/dev/stand.sh init
bash infra/dev/stand.sh trust-linux
bash infra/dev/stand.sh build
bash infra/dev/stand.sh prepare
```

`init` creates unique DB/admin/two test-user credentials, a 90-day private CA,
two separate loopback TLS certificates and an imported invite-only realm.
The CA signing key is discarded after issuance. No committed credentials,
password grant, certificate bypass or public listener is introduced.
It refuses nonempty roots. If the default root already contains manual
setup data, set `LOCUS_DEV_ROOT` to a new absolute private Linux path and
keep that variable in every terminal. Generated Compose project names
are scoped to the unique setup subject; the fixed loopback ports still
allow only one running stand at a time.

`trust-linux` explicitly installs the generated public CA into Linux's
trust store, printing its SHA-256 fingerprint. On Windows, copy **only**
`$HOME/.local/share/locus-dev/bootstrap/ca.crt` (or the actual configured
root) using WSL Explorer, inspect its SHA-256 certificate fingerprint
against the printed value, and import it into Current User → Trusted
Root Certification Authorities. For example, after verifying the
certificate, PowerShell:

```powershell
Import-Certificate -FilePath C:\\path\\to\\ca.crt -CertStoreLocation Cert:\\CurrentUser\\Root
```

`prepare` starts the private database/identity, mounts the bounded stage,
migrates, provisions both generated subjects, creates the original demo
pack and enqueues it using a persistent request UUID. It is safe to rerun
against the same intact bootstrap and volumes. The credentials and all
private keys remain under the private bootstrap directory. Read the
locally generated `bootstrap/login.txt` (player A, TestPlayer) and
`bootstrap/login2.txt` (player B, TestPlayer2). Only A owns the initial demo.
Do not share or commit either login file or `bootstrap/env.sh`.
Existing generated single-account stands remain usable: do not regenerate
their realm or credentials. Create B via the manual Keycloak/provision
procedure in section 2; use a different immutable subject and handle. The identity
container gets only its own TLS material and imported realm. Start the
API and scheduler as described in step 3, then use `test_online.bat`.
CI exercises the same generated realm and separate identity/API TLS leaves through real Keycloak browser-code/PKCE, refresh rotation and authenticated HTTPS /me. The first boot still requires a functioning Linux Docker Engine and
Windows/Linux loopback connectivity. Certificate renewal is not automated;
these certificates are short-lived test-only material. When retiring a
stand, remove its CA from both OS trust stores explicitly. Do not delete
or reset a real database to recover a disposable setup.

## 1. Prerequisites and TLS (one-time, manual alternative)

Use Ubuntu 24.04 (e.g. WSL2 Ubuntu on the Windows PC) with .NET 10 SDK,
CMake 3.25+, C++ compiler, Python 3, Git, Docker Engine and Compose v2.
The worker requires **rootful Docker Engine running in the same Linux
environment/mount namespace**, with access for your non-root developer
user. Docker Desktop's remote daemon/context, rootless Docker and
Windows-mounted storage are not supported by this harness. Verify that
Windows loopback forwarding to Linux ports 5444/5445 works. If not, use
an explicitly configured trusted local tunnel; do not bind to a public
interface or bypass certificate validation.

Clone LOCUS on the native Linux filesystem. Create a private development
certificate with IP SAN 127.0.0.1 (e.g. using your local development CA).
Trust that CA in both Linux and Windows (browser and WinHTTP), not the
private key. Follow [identity TLS setup](../identity/README.md) for the
restricted Keycloak-readable certificate/key directory. The API PEM key
must be readable by the non-root Linux API operator. Do not commit keys,
export a CA private key to Windows, or turn off TLS verification.

The quick-start commands above generate the TLS and credentials automatically.
For manual setup instead, in a private shell configuration outside the checkout (mode 0600), set
these environment variables, supplying actual unique values:

```sh
export LOCUS_DEV_ROOT="$HOME/.local/share/locus-dev"
export LOCUS_DEV_DB_PASSWORD='REPLACE_WITH_RANDOM_HEX'
export LOCUS_IDENTITY_ADMIN='local-admin'
export LOCUS_IDENTITY_PASSWORD='REPLACE_WITH_UNIQUE_PASSWORD'
export LOCUS_IDENTITY_TLS_DIR='/absolute/private/identity-tls'
export LOCUS_DEV_API_CERT='/absolute/private/api/tls.crt'
export LOCUS_DEV_API_KEY='/absolute/private/api/tls.key'
```

Generate the DB password once with `openssl rand -hex 24`. Retain it for the
named database volume; do not regenerate on each launch. Load the same
configuration in each Linux terminal. No password is needed by the game
launcher. Keep unrelated API configuration and Docker contexts out of
these dedicated shells.

## 2. Build and initialize (manual alternative)

From the Linux checkout:

```sh
bash infra/dev/stand.sh build
bash infra/dev/stand.sh services
bash infra/dev/stand.sh storage
bash infra/dev/stand.sh migrate
```

The services use loopback-only ports 5432 (PostgreSQL) and 5444 (Keycloak).
The separate workspace stage uses a 384 MiB/1024-inode tmpfs; sudo is
required only for mounting/unmounting. Object data and database data are
persistent. Do not reuse real accounts or storage. Use a capacity-limited
Linux filesystem for the object and input directories.

Open https://127.0.0.1:5444/admin/ in the browser, log into the local
admin console, select the **locus** realm, create a test user and assign
a non-temporary password. Copy the immutable subject UUID from the user
details. Then:

```sh
bash infra/dev/stand.sh provision SUBJECT_UUID TestPlayer
# Copy the returned LOCUS player UUID (not the Keycloak subject).
bash infra/dev/stand.sh demo PLAYER_UUID
```

This creates and queues **LOCUS Test Pulse / First online play**, a
16-second original 120 BPM PCM click track with cardinal, diagonal and
repeated notes. No external music or copyright-sensitive assets are
needed. The fixture goes through the real worker publication path.
Run the demo command once per test account. Its printed pack path may
also be imported into the offline game for direct comparison. The Windows
CI build also publishes a separate `locus-online-test-map` artifact
containing the same generated map, so offline testing requires no Linux stand.

## 3. Start the two independent processes

In separate Linux terminals with the same environment:

```sh
bash infra/dev/stand.sh scheduler
```

```sh
bash infra/dev/stand.sh api
```

The scheduler processes one replay and one publication per cycle, sleeps
when idle, and reconciles interrupted claims only after proving exclusive
workspace ownership. Infrastructure retries are bounded (4/8/16 seconds);
unknown workspace entries or surviving worker containers stop recovery. It prints completed job JSON. Wait for publication state
`succeeded`. The API binds HTTPS loopback only; publication HTTP ingress
is disabled by default, delivery and attempts are enabled. For invited local
publication testing, start only the API with
`LOCUS_DEV_HTTP_PUBLICATION=1 bash infra/dev/stand.sh api` (stop the old API first;
no database reset or worker rebuild). Never expose this stand publicly.
In the signed-in Windows editor SET tab, save all difficulties, click PUBLISH,
wait for PUBLISHED, then open ONLINE MAPS and refresh the catalog. RETRY
reconciles the same request if a transport error occurs. The editor retains
one immutable pending publication per API origin/player, resumes after a
restart, and offers local PAUSE/RESUME. Pausing cannot undo server work.
Interrupted uploads retry the same UUID and bytes up to three upload runs. Check:

```sh
bash infra/dev/stand.sh status
curl --fail https://127.0.0.1:5445/api/v1/maps
```

Expect schemaVersion 37 and a catalog containing LOCUS Test Pulse. Do not
use `curl -k`. On Windows, the same HTTPS readiness URL must be trusted
and reachable before launching the game.

## 4. Windows client

Update the Windows checkout and run the existing launcher in a new
Command Prompt:

```bat
git pull --ff-only
cd C:\Projects\LOCUS
test_online.bat
```

Alternatively download/extract the latest successful Windows CI artifact
and launch the portable executable from PowerShell with:

```powershell
$env:LOCUS_ONLINE_ISSUER = 'https://127.0.0.1:5444/realms/locus'
$env:LOCUS_ONLINE_API = 'https://127.0.0.1:5445'
.\locus.exe
```

Without the two variables the client runs offline. No token or credential
is passed on the command line.

### Manual acceptance checklist

The first physical Windows/WSL playtest succeeded: sign-in, catalog/download,
HD gameplay, replay submission and a server-verified result (10.7 PP).
The following broader scenarios have not all been confirmed manually.

- Sign in from HOME as A, not the admin. Save and publish a disposable
  editor set, wait for PUBLISHED, then sign out. Sign in as B (switch the
  browser identity if necessary), find and download A's publication.
  Verify B's profile has a distinct server player UUID.
- Open ONLINE MAPS; select Test Pulse, download and play NM. Complete the
  chart; Results should progress from saving/pending to accepted and
  SERVER VERIFIED, with PP and NOT RANK APPROVED.
- Return to ONLINE, open SCORES and refresh. The verified attempt should
  appear with its server PP, accuracy, combo, mods and approval status.
- Return to catalog, test 75% HT and 125% DT, and verify server-issued RD.
- Disconnect the client network after issuing an attempt (or temporarily
  stop only the API), finish a run, verify the pending replay survives a
  normal client restart, then reconnect. It should send the same attempt.
- Test sign-out/sign-in, queue retry, and confirmed local discard on a
  deliberately disposable failed record.
- Check that online scores do not appear in offline history and that
  local PLAY/editor/import remain usable.

The current test service has conservative quotas (32 unresolved attempts
per player, four active, 128 new attempt identities per rolling 24 hours).
Verified history no longer exhausts unfinished admission capacity. Failed
raw records still consume their bounded retention budget; do not reset or
delete real records to bypass it. Private ranking approval, online score history, profiles, revision leaderboards
and global ranking are implemented. Also test editor SET publication, download by a second account, and the
ranking/profile updates after explicit operator approval. For W7.2, interrupt a publication during upload and again during validation,
restart and sign in as the same owner; it must recover the original UUID.
Switch to B and confirm no A queue/status appears; return to A, resume, and
verify the catalog has no duplicate. Pause during transfer and restart: it
must stay paused until RESUME. Physical acceptance remains pending. Public hosting is
not part of this playtest.

## 5. Stop and resume

Stop the foreground API and scheduler with Ctrl+C; the scheduler finishes
its current bounded job before exiting. Do not force-kill it unless
necessary. Stop the database/identity containers without deleting volumes:

```sh
bash infra/dev/stand.sh stop-services
bash infra/dev/stand.sh unmount --scheduler-stopped
```

Next session, from the same Linux checkout and with the same private root:
```sh
bash infra/dev/stand.sh services
bash infra/dev/stand.sh storage
```
For an update, stop both foreground processes first, run
`git pull --ff-only`, then `bash infra/dev/stand.sh build` and
`bash infra/dev/stand.sh migrate` with the database running. Start the
scheduler and API in separate terminals as in section 3; run
`bash infra/dev/stand.sh status` in a third terminal to inspect containers,
stage and trusted HTTPS readiness. Status exits nonzero if identity or API
HTTPS checks fail; scheduler health is checked in its own terminal.
Verify after restart that both accounts, A's publication and B's verified
history remain accessible. Do not re-provision or publish the sample on every start. If a worker or upload crashed, use
the documented explicit reconciliation procedures in [server README](../../server/README.md).
No script clears a dirty workspace, deletes volumes, changes OS trust or
automatically grants Docker access. This is a private integration harness;
broader Windows/WSL and hardware acceptance remains to be tested.

Supported rank moderation commands refresh the snapshot atomically. After any out-of-band eligibility edits, run `bash infra/dev/stand.sh refresh-ranking`. This rebuilds the global ranking snapshot, not score approval. No public ranking writes; private auto-approval is off by default.

For a trusted local ranked test, use `bash infra/dev/stand.sh ranking revision REVISION_UUID rank` and restart the scheduler with `LOCUS_DEV_AUTO_RANK=1 bash infra/dev/stand.sh scheduler`. Existing verified results can be explicitly approved with `bash infra/dev/stand.sh ranking score ATTEMPT_UUID approve`. Use `publish` instead of `approve` to grant board-only visibility without global PP (including Unranked maps). To revoke both use `revoke`, to remove a map from ranked use `unrank`. Changes refresh global PP atomically. Auto-approval is off by default and must never be used as public anti-cheat.

For W7.4, use SET / WITHDRAW ONLINE (confirm) as A. Verify B cannot
find or download any version, issue attempts or submit a new replay for
the withdrawn set; a previously downloaded copy remains playable offline.
Then use RESTORE ONLINE as A. The same published package is available,
but is unranked; previously approved scores remain historical. Check the
owner list while withdrawn and repeat with a queued upload or replay.
Individual difficulty removal is a full saved snapshot update for now.

For W7.5, disconnect before and immediately after attempt issuance, then retry
with the same UUID or quit and reconnect. Repeat quitting mid-play and restarting
before replay upload; verify QUEUE reconciles the old attempt before a new launch.
A durable replay must be uploaded rather than abandoned. Switch to B while A
has a pending intent/replay, and back to A; neither account may see or mutate
the other's pending work. Repeated abandoned unused attempts must not exhaust
the active-attempt quota. Accepted score history must remain unchanged after
retry, cancellation or restart. Record the real Windows/WSL results separately.

For W8.1, publish a set with several difficulties, mapper and Unicode tags.
Search by title/artist/mapper/tag, including Cyrillic and decomposed accents;
verify literal percent/underscore matching, rank and star filters, star
ordering and NEXT with the same query. VIEW SONG SET shows all current
difficulties, mapper, publisher, tags and download size. Rapidly issue a
new search while a previous one loads; old results must not reappear.
Withdraw the set and verify another account cannot find or open it.
Publish a set with background art and verify the thumbnail appears in its
set detail; maps without art and old publications have a fallback. The
10k-set fixture is isolated in backend CI.

For W8.2, interrupt a DOWNLOAD during transfer, restart and sign in to the
same account. Verify RETRY DOWNLOAD resumes the same immutable request,
progress reaches verifying/installed, and DISCARD REQUEST removes only the
pending request. Sign in as the other account and confirm no pending request
leaks. Repeat a completed download to exercise the verified archive cache.
Ordinary PLAY library integration is not yet implemented.

### Operator diagnostics and storage maintenance

`bash infra/dev/stand.sh queue-status` returns the eight publication/replay
uploading, retryable, queued and running buckets (including zero counts),
logical reserved bytes and oldest activity timestamps. Publication timestamps
are request creation, replay timestamps are receipt or issuance; these are
not exact queue-wait durations. Ranking refresh time is a snapshot timestamp,
not a lag measurement. Filesystem capacity and available bytes are sampled
separately. The command needs a ready DB and private object root, but no
worker or staging lock; it is included in `stand.sh status`.

Use `bash infra/dev/stand.sh object inventory`, `object reference-audit`,
`object scrub HH [AFTER_SHA256]` and `object reap-pending --apply` via the
same stand wrapper. See [storage maintenance](../storage/README.md) for
limits and busy/retry semantics. Committed orphan removal is an explicit,
reference-checked quarantine/sweep operation; never delete files manually.

### Offline backup (generated stand only)

Stop the foreground API and scheduler gracefully in their terminals.
Keep PostgreSQL running; stop the identity container using the wrapper.
Use a private backup parent on a separate durable Linux volume:

```sh
bash infra/dev/stand.sh stop-identity
mkdir -m 700 /absolute/private-backups
bash infra/dev/stand.sh backup /absolute/private-backups/backup-001 --offline
bash infra/dev/stand.sh verify-backup /absolute/private-backups/backup-001
bash infra/dev/stand.sh services
```

The backup takes an exclusive stand lifetime lease and object-root lease,
requires a clean identity shutdown and no other DB client sessions or worker
containers, then captures a custom PostgreSQL dump, the stopped Keycloak
data volume, immutable objects (including quarantine but excluding pending
transfers), and the generated bootstrap configuration. A versioned manifest
records the Git commit, image IDs, original root and file SHA-256; object
archive members are separately verified against their content names before
atomic publication. The output contains credentials, password hashes, TLS
private keys and player data: keep it owner-only, encrypted at rest and
off-host. Do not copy it to a public share or Git. Verification detects
corruption, not malicious replacement of both data and manifest.

Do not run direct SQL, raw dotnet, Docker or unwrapped services during backup;
the stand lease cannot control external processes. Older running stand
processes started before this lease was introduced must be stopped manually.
The procedure is offline, not a hot/distributed snapshot.

### Restore to a new private stand

On a fresh Linux host, install the prerequisites, check out the exact Git
commit in the backup manifest and build it with the existing stand build
command. The PostgreSQL logical dump targets the same major version (17);
the embedded Keycloak data requires the exact recorded identity image.
Use an empty, canonical, owner-only root and the private backup directory:

```sh
export LOCUS_DEV_ROOT="$HOME/.local/share/locus-restored"
bash infra/dev/stand.sh build
bash infra/dev/stand.sh restore-backup /absolute/private-backups/backup-001 --fresh
bash infra/dev/stand.sh trust-linux
bash infra/dev/stand.sh services
bash infra/dev/stand.sh storage
```

The restore verifies every archived object, rejects unsafe archive members,
recreates local bootstrap paths without sourcing archived shell text,
refuses existing Compose containers or volumes, restores PostgreSQL in a
single transaction and the stopped identity data to a newly created volume.
It then audits database/object references. It never deletes or overwrites
an existing stand. On any failure, inspect the partially restored fresh
root and project; do not rerun against them. Do not run `init` or `prepare`
on restored data. Restore is for trusted private backup media only, not
untrusted archive import.

Trust the restored public CA on the Windows client as usual, then start
the API and scheduler. Verify both logins, existing maps and replay
playback, a new verified attempt, leaderboard and historical data. Record
wall-clock restore duration and the gap between last committed data and
the backup snapshot. Actual fresh-host restore/RPO/RTO acceptance remains
open; the implemented restore path is not a production recovery guarantee.

### Read-load evidence

The private backend CI authorization integration extends its disposable
10,000-set catalog with 100,000 synthetic verified scores from 1,000 players.
It rebuilds the real ranking and checks catalog search, map leaderboard,
global ranking, profile and history under ten persistent concurrent clients.
The `locus-private-read-load` artifact records each endpoint's p50/p95/p99/max,
sample count and 250 ms target result, plus CPU/memory and fixture size.
Failures of HTTP status, response size or identity/ranking assertions fail
the test. CI latency misses are reported, not silently converted to passes
on a release host. This synthetic fixture must never run on player data.

`stand.sh object release-raw` previews expired retries and old failed raw
reference batches; append `--apply` to commit. It never removes files or
receipts. Then use reference audit, quarantine and sweep separately.

Scheduler automatically processes bounded raw retention batches hourly;
physical object cleanup remains explicit. The load artifact also includes
replay-timing.json from real short-chart integration cases: execution and
queue-wait p95 are separate. This small-sample CI diagnostic is not the
representative release-host verification benchmark.

`stand.sh queue-check` exposes the threshold probe (JSON and exit 0/2/1).
The ordinary stand status incorporates this check. Poll from a private
monitoring service and route nonzero results to the operator; no alert
delivery daemon is bundled.

For closed-beta onboarding, create a Keycloak identity and use
`stand.sh invitations issue SUBJECT NAME`. Enable
Registration__InvitesEnabled=true in the API environment; the desktop
creates the invited profile on explicit first sign-in. No manual SQL
player insertion is needed. Use `stand.sh invitations revoke SUBJECT`
before redemption to cancel. Existing generated playtest setup remains
unchanged. This is not public registration or email recovery.

Publication rights version 1 is mandatory for new HTTP requests. Existing
private publication outbox v1 is not automatically migrated: preserve the
record/archive and reconcile its server UUID, then explicitly confirm a new
publication if appropriate. No previous job or operator import is treated
as a rights declaration.

Private data-subject inbox: `stand.sh privacy list [AFTER]` and
`stand.sh privacy resolve ID fulfilled|declined`. Resolve only after
actual delivery or separately verified disposition. Do not send personal
data or operator queue output to public logs. This command does not erase
data or produce an export by itself.

For a pending export, `stand.sh privacy export REQUEST_UUID /absolute/private/review.json`
writes a bounded private metadata snapshot in a 0700 directory. It does
not resolve the request. Review the file, address excluded categories
(provider data/raw files/internal records), verify recipient and deliver
securely before recording fulfillment. Never publish this file or log its
contents. Existing output is never overwritten.
