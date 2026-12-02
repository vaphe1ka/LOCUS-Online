# LOCUS backend — private development slice

.NET 10 (ASP.NET Core Minimal API), PostgreSQL 17, Npgsql 10.0.3.
The C++ worker remains the sole implementation of gameplay calculations.
This is a runnable private development service, **not a public deployment**.
There are no public account creation, token issuance or competitive score approval endpoints.
Authenticated map upload, server attempts and replay admission are available only with explicit private opt-in.
The optional JWT bearer resource-server boundary authenticates already provisioned players.

For the complete native-client playtest, use the [private online test stand](../infra/dev/README.md). The long-running `queues run STAGE INPUT` command alternates the existing replay and publication paths, waits two seconds when idle, and stops on infrastructure failure. Ctrl+C stops after the current bounded job; `queues cycle STAGE INPUT` executes one cycle. No automatic running-claim recovery or HTTP worker execution is introduced.

## Local start

Install .NET 10 SDK, Docker and CMake (for the worker). Start a disposable
local PostgreSQL instance, replacing the sample password:

```sh
docker run --rm --name locus-dev-db -p 127.0.0.1:5432:5432 \
  -e POSTGRES_DB=locus -e POSTGRES_USER=locus \
  -e POSTGRES_PASSWORD=dev-only-change-me postgres:17
```

In another shell:

```sh
export ConnectionStrings__Locus='Host=127.0.0.1;Port=5432;Database=locus;Username=locus;Password=dev-only-change-me'
dotnet run --project server -- migrate
dotnet run --project server
```

Default URL: http://127.0.0.1:5080. Do not expose externally. The migration
is explicit, transactionally applied under an advisory lock, and records
a checksum. Re-running it is safe; an incompatible migration history
fails. The schema is now version 37. Numbered embedded migrations are append-only;
a valid older prefix is upgraded atomically. Gaps, unknown versions and
checksum mismatches are rejected. Readiness checks the complete history,
not just its largest version. Production will require distinct migration
and application database roles, TLS, backup and secret management.

```sh
curl http://127.0.0.1:5080/health/ready
curl 'http://127.0.0.1:5080/api/v1/maps?limit=20'
```

An empty catalog is expected until the operator publishes a validated package.
See [HTTP contract](../protocol/openapi.yaml). Only current published
revisions appear in the catalog; only active users have visible profiles.
Leaderboards resolve a published ranked package revision to its competition,
with one best approved Performance V4 score per active player across equivalent
package revisions. Attempts/replays still refer to exact immutable packages. The provisional ordering is PP, then accuracy, then attempt
ID. The revision response is a bounded top-N. Global rankings are available separately at `GET /api/v1/rankings/players`.

## Private player authentication

Without both settings below, no authenticated endpoint is usable. If only
one setting is supplied or the issuer is not HTTPS, startup fails.
For the selected local Keycloak realm see [identity setup](../infra/identity/README.md).
Alternatively configure a trusted OIDC issuer which issues delegated user access tokens:

```sh
export Auth__Issuer='https://identity.example'
export Auth__Audience='https://api.example'
```

These are placeholders, not a deployed identity provider. The API uses
Microsoft JWT Bearer, HTTPS discovery/JWKS, exact issuer and audience,
RS256 signatures, access-token type at+jwt or application/at+jwt,
expiration and 30-second clock skew. It requires the exact scope
`locus.player` and a case-sensitive issuer/subject mapping to an active
server player. The issuer must grant this scope only to delegated human
user sessions, not client-credentials grants, and issue short-lived access
tokens. Do not reuse a client ID as the API audience. No ID tokens,
local IDs, emails, client-supplied player IDs or roles authorize requests.
No bearer token is persisted. Unmapped/disabled players are denied on
each private request; unlinking or disabling takes effect on the next
authorization decision. Private routes require this policy by default;
only explicit public reads and health routes are anonymous.

`GET /api/v1/me` returns the authenticated server player's ID, display name
and creation time. Invalid/missing tokens receive 401, valid tokens lacking
the required player authorization receive 403. Responses are not cacheable.
The service still binds to loopback by default; require HTTPS at ingress
before any remote access. The private Keycloak realm supports authorization code with mandatory S256
PKCE and rotating refresh credentials. The operator-only provision-player
command creates a new server player and identity atomically; delegated or
impersonated tokens with an act claim are denied. The desktop has optional native browser sign-in and session restoration;
production deployment and immediate session revocation remain pending. CI uses a
disposable HTTPS discovery issuer and test signing keys, never a production
validation bypass.

The authenticated owner library is available at `GET /api/v1/me/sets`
(limit 1–100, default 50, cursor `after` is the preceding page's server
set UUID) and `GET /api/v1/me/sets/{id}`. The list also accepts exact
`authoringId` without a cursor, for the editor's saved local identity.
Lists use the stable authoring-ID
order and return the current package publication UUID. Detail returns all
current server difficulty/revision IDs alongside local authoring IDs and
gameplay digests in one SQL snapshot. Foreign/missing details return 404;
foreign/missing cursors return an empty page. Synthetic developer rows and
historical packages are excluded. Both reads require an active player and
are no-store. The native SET panel displays the current set/publication
identity from the exact owner lookup; persistent publication outbox and
optimistic publication updates remain W7.2/W7.3 work.

Publication preconditions are frozen in the job and checked under the set
row lock at commit. A stale base or wrong owner is rejected with
`failureCode: base_conflict`; an exact retry gets the original receipt.
Successful job receipt and new map pointers commit atomically. Historical
archive bytes never reactivate old revisions. Schema 14 allows an explicit
current-base update with historical bytes as a new publication, without
resurrecting old competition rank status. Schema 12 requires
the updated native client; pre-upgrade HTTP jobs cannot make new blind
updates. Finish/reconcile old uploads before updating both processes.

Schema 13 introduces competition identity: each pre-migration revision
starts a separate competition (no retroactive score merge); new package
updates reuse the previous active competition only for the same stable
difficulty, authoritative gameplay/audio digests, rule version and decoded
duration. Metadata-only updates retain rank status and approved scores.
Changed/removed difficulties immediately cease contributing to global PP,
while historical package/score links remain immutable. Ranking a package
member changes the whole competition's rank status. Global PP rebuilds
atomically when a ranked active competition is replaced or removed.

Schema 15 adds owner set withdrawal/restoration through
`PUT /api/v1/me/sets/{id}/visibility`, using the expected current publication
and visibility version. Withdrawal atomically hides every previously public
revision of the set, preserves historical data and current membership, clears
ranked status and refreshes global PP. Restore reopens only those revisions
withdrawn by the set operation, unranked. Old attempts and admitted publication
updates cannot survive a visibility generation change. A held set is never
restorable by its owner. Owner mutations are audited; the moderator workflow
and physical acceptance remain separate tasks. Schema 16 withdraws omitted
difficulties atomically with a full set update and records the owner and
replacement publication in difficulty_removal_audit. Old mixed archives are
blocked from delivery; private verified history remains available.

## Operator worker commands

Build the portable worker as described in [workers](../workers/README.md).
Linux container mode is the default and requires an explicitly selected
local image ID, a non-root operator with access to the trusted local Docker
daemon, and a dedicated bounded staging mount. See [worker isolation](../infra/worker/README.md)
for the exact setup. The HTTP API must not have daemon access.

```sh
dotnet run --project server -- worker inspect /private/input.locuspack /private/stage
dotnet run --project server -- worker verify /private/stage DIFFICULTY_ID GAMEPLAY_SHA256 AUDIO_DURATION_MS RATE_PERCENT MOD_FLAGS MOD_SEED /private/input.replay
```

The adapter uses an argument array, clears inherited environment, limits
stdout/stderr by bytes, enforces a 60-second job budget and removes the
named isolated container even on cancellation. It checks the worker response
envelope and exact typed response contract, including unique keys, calculation
versions, package budgets, attempt identity/configuration, grade totals,
accuracy, combo, timing and histogram invariants. Output is serialized
from validated DTOs; rejection diagnostics are not forwarded. Persistence
remains pending.
The operator owns trusted private paths, independently decoded duration,
immutable stage contents and cleanup. No ranking approval is inferred.

Explicit `LOCUS_WORKER_MODE=trusted-local` and absolute `LOCUS_WORKER_PATH`
enable direct execution for trusted development inputs only. This mode
is not a sandbox and must never receive uploaded files.

## Media inspection

Build the separate FFmpeg-based image as described in
[worker isolation](../infra/worker/README.md). Run:

```sh
dotnet run --project server -- worker media /private/stage/music.wav EXPECTED_SHA256
```

The digest comes from structural package inspection. The adapter checks the
file bytes before and after isolated decoding and returns exact PCM sample
frames, rate, channels and nearest-millisecond duration, or decoded image
dimensions. No client duration or container metadata is authoritative.
The file must remain exclusively owned and immutable during the operation.
This is a separate operator step; it does not itself publish a package
or attest compatibility with the desktop decoder.

## Complete package preparation

```sh
dotnet run --project server -- worker prepare /private/input.locuspack /private/empty-stage
```

Requires both immutable image IDs and a fresh bounded tmpfs stage.
The private preparation command hashes the original archive, inspects
and extracts it, independently inventories regular files and verifies
their content digests, decodes the actual audio/background, then validates
every chart against the decoded sample duration in a read-only worker.
The timing worker returns the same inspection, bound to the exact sample
count and rate. The adapter checks the original archive and stage again
before returning one typed preparedPackage result. No partial result
is published. The operator must discard the stage after failures.
This is not durable storage or a public publication transaction.

## Durable private object storage

The first implementation of IBlobStore is a Linux filesystem content store.
Provision a separate durable filesystem with an operator-owned mode-0700
directory (not a worker mount or web root):

```sh
mkdir -m 700 /private/objects
export LOCUS_OBJECT_ROOT=/private/objects
dotnet run --project server -- worker store /private/input.locuspack /private/empty-stage
```

The command prepares the package in process, then persists the original
archive and all validated constituent files. It returns a typed
storedPackage receipt only after every object has committed. Logical keys
are sha256/<64 lowercase hex>; physical objects are ROOT/<first two hex>/<hash>.
Writes stream through bounded buffers, check expected length and digest,
fsync the file, then atomically rename without replacement and fsync the
directory. Existing objects are verified, not overwritten. The store
requires a filesystem supporting renameat2 RENAME_NOREPLACE and durable
file/directory fsync. Do not use tmpfs or an unverified network filesystem.

For operator diagnostics and trusted private blob import:

```sh
dotnet run --project server -- object put /private/blob SHA256 BYTES
dotnet run --project server -- object verify SHA256 BYTES
```

These commands do not approve or publish a map/replay. A failed batch can
leave complete unreferenced blobs; crash leftovers have private pending
names. No automatic garbage collection or deletion API exists yet.
See [object storage](../infra/storage/README.md) for boundaries.

## Private transactional map publication

```sh
dotnet run --project server -- publish-map PLAYER_ID /private/input.locuspack /private/empty-stage
```

Operator-only: PLAYER_ID is an existing active server account, not a
client-provided identity. Requires the same isolated workers, private
archive/stage, object root and migrated database as above. It prepares
and stores the package in process, then atomically records the package
inventory, decoded audio properties, server IDs and current chart
revisions in PostgreSQL. No DB transaction is held during worker jobs.
The active account is checked again inside the transaction. The HTTP API has no Docker access; the independent scheduler handles
queued uploads when private HTTP ingestion is enabled.

Each owner has an independent namespace of authoring IDs. A complete
package replaces the current set snapshot (including removed charts);
historical revision content and IDs remain intact. Exact archive and
difficulty-version retries return the same publication and revision IDs,
even after a newer publication, without reactivating the old version.
New revisions are published unranked. Ranking approval is separate.
Failed transactions leave no partial catalog metadata but may leave
unreferenced objects. Private upload admission and authenticated delivery
are available with explicit opt-in; public hosting is not enabled.

## Private durable publication queue

The scheduler is a separate operator process; the HTTP API still has no
Docker access. A committed raw blob is not a publication. First use
object put with the exact digest and byte length, then admit a job:

```sh
dotnet run --project server -- publication-queue enqueue PLAYER_ID REQUEST_UUID SHA256 BYTES
mkdir -m 700 /private/queue-input
dotnet run --project server -- publication-queue run-one /private/empty-stage /private/queue-input
```

Use a dedicated bounded empty tmpfs stage as for worker prepare, and a
separate private empty input directory on a capacity-limited filesystem.
The operator invokes run-one repeatedly under supervision, not from
the API. It processes at most one queued job, FIFO by admission order,
or returns idle. A durable database slot and non-pooled scheduler lock
exclude concurrent scheduled execution. Do not run direct operator
worker commands alongside the scheduler on the same host.

Admission serializes owner/request idempotency and enforces at most two
pending jobs per account, 32 globally and 2 GiB of logical pending input.
These are initial private defaults, not public upload or disk quotas.
The same owner/request UUID is bound to exact archive digest and size.
Reusing it with different bytes fails; terminal states are retained.

The scheduler verifies and copies input from the object store to private
staging, checks the active owner, calls the same isolated preparation and
transactional publication path, and records the publication ID or a
rejection. No database transaction is held during processing. A crash,
unexpected exception or uncertain container cleanup leaves the job
running and prevents any further scheduled execution. After stopping
the scheduler, confirming all labeled worker containers are gone and
clearing both work directories, the operator may explicitly recover:

```sh
dotnet run --project server -- publication-queue recover JOB_UUID /private/empty-stage /private/queue-input --reconciled
```

The scheduler checks both empty directories, the bounded stage mount and
absence of labeled containers before claiming or recovering. This requeues
the job or marks it failed after three claims. Retrying a
committed publication is safe because its content identity is immutable.
No automatic lease expiry or reaper is enabled. Production supervision,
distributed execution, disk quotas, object lifecycle and authenticated
HTTP admission/status are implemented below; public deployment is not enabled.

## Authenticated HTTP publication ingress (private opt-in)

The API process needs the private object root, but must not have access
to the Docker socket. The scheduler remains a separate operator process.
For this single-host backend both processes must have trusted access
to the same object storage; use separate runtime credentials and a
capacity-limited filesystem. Enable only in a controlled environment:

```sh
export Publication__HttpEnabled=true
export LOCUS_OBJECT_ROOT=/private/objects
dotnet run --project server
```

PUT /api/v1/map-publications/{requestId}?base=none (create) or
`?base=PUBLICATION_UUID&set=SET_UUID` (update) accepts only an exact
Content-Length (1..320 MiB), application/octet-stream, and the
X-Content-SHA256 lowercase hex header. No content encoding or chunked
transfer. The bearer token identifies the active server account; no
owner ID is accepted. The request UUID is scoped to that account.
The service reserves quota transactionally before reading the body,
streams the exact bytes into IBlobStore with a three-minute deadline,
then marks the job queued only after durable digest-checked commit.
There is no archive/media parsing, temporary full-body buffering, or
worker execution in the HTTP process. GET on the same URL returns
owner-scoped job state; both responses are no-store.

Identical declared digest and size for an existing UUID return its
status without writing again; different bytes declared for that UUID
return 409. Clients should GET status before retransmitting a body.
Pending jobs return 202 from PUT with Location, terminal jobs return
200. A failed upload is terminal; use a new UUID for a new request.
The scheduler returns the final publication ID after validation.

In addition to pending quotas, HTTP reserves at most two simultaneous
uploads globally and one per account. New HTTP UUIDs are capped at 128
globally and eight per account per rolling 24 hours, regardless of outcome.
Unresolved and unsuccessful retained HTTP jobs count separately against
128 jobs / 16 GiB globally and eight jobs / 2 GiB per account. Successful
receipts and package references are retained but no longer consume this
raw admission budget. Physical object capacity is separately enforced;
unsuccessful raw retention policy is still pending.
These private defaults are not a public service capacity promise.
Quota exhaustion returns 429 without streaming a new archive to storage.
For actual isolation use distinct security domains (e.g. separate services
or hosts with a shared storage backend); a common Unix UID on the current
filesystem backend is not a privilege boundary. Do not expose this setup
publicly.

A crash or unavailable DB during upload finalization may leave a durable
uploading reservation. Stop all API writers, reconcile pending files
and committed objects, then explicitly close the publication upload reservation (retryable until the third run):

```sh
dotnet run --project server -- publication-queue abort-upload JOB_UUID --api-stopped
```

Never invoke this while any API writer is active. No automatic expiry
or slot stealing is permitted. All retained references, even failed
uploads, must be considered by future object lifecycle tooling.

## Server-issued attempts and replay admission (private opt-in)

```sh
export Attempts__HttpEnabled=true
export LOCUS_OBJECT_ROOT=/private/objects
dotnet run --project server
```

Before playing, the client chooses a UUID and issues a PUT to
/api/v1/attempts/{requestId} with application/json and exact Content-Length.
The body (at most 1024 bytes) has exactly revisionId, ratePercent and
modFlags. Only current published package-backed revisions with the
supported difficulty version are issuable. The server resolves the player
from JWT, creates its own attempt UUID, binds the revision and rule
versions, and generates a cryptographically random 32-bit Random seed
when the RD flag is set. Autoplay and mutually exclusive mods are denied
at the protocol boundary. C++ remains the authority for gameplay.

The response includes the authoritative gameplay digest, decoded audio
duration, settings, rule versions, issuance/expiry times and state.
Exact retries return the same attempt and seed; changed settings return
409. GET on the same URL resolves only that player's attempt. The private
submission window is 72 hours, including long tracks at reduced rate.
This is not proof that the replay was played after issuance. The state
expired is derived for an unsubmitted expired attempt. Existing issued
attempts can submit against their original published revision after
a map update; withdrawn revisions cannot accept new replay reservations.

PUT /api/v1/attempts/{requestId}/replay accepts raw LOCREP04 bytes
(application/octet-stream, exact Content-Length, X-Content-SHA256).
No client player ID, score summary, PP, duration, seed or rule version
is accepted in the body or used as authority. The server reserves the
replay identity and quota before reading the bytes and uses the same
streaming object store transport as map ingress. The maximum is
18,000,036 bytes (the portable replay codec limit). Only committed bytes
become queued; the attempt is bound to that digest and length, even if
the upload fails. Exact retries return state without another write.
No worker is run in the HTTP process.

The initial private budgets are four active attempts per account,
32 unresolved attempts per account and 1024 globally;
128 new attempt identities per account and 4096 globally per rolling 24 hours
(including pre-issuance abandonment tombstones); 32 pending replay
jobs globally, two per account; unverified replay references are capped
at 2 GiB globally and 128 MiB per account. Verified replays and their
receipts remain retained but no longer consume unfinished admission slots
or byte budgets; the physical filesystem and daily issuance cap still apply.
Both map and replay uploads
share the same two global / one per-account simultaneous upload slots.
Unused attempts stop consuming admission capacity after abandonment,
expiry or revocation; immutable receipts and tombstones remain stored for
idempotency until a proper lifecycle policy exists. An authenticated
`PUT /api/v1/attempts/{requestId}/abandon` with the original issuance JSON
returns 200 for an abandoned issued attempt, 204 for a pre-issuance tombstone,
or 409 for conflicting settings or reserved/accepted replay. Tombstones are
owner-scoped and do not resolve hidden revision identities. A crashed upload can be explicitly marked failed only
after stopping all API writers and reconciling the store:

```sh
dotnet run --project server -- abort-replay-upload ATTEMPT_UUID --api-stopped
```

Queued is not verified. The independent verifier below produces
mathematical results; no public leaderboard entry is approved by it.

## Independent replay verification

```sh
dotnet run --project server -- replay-queue run-one /private/empty-stage /private/queue-input
```

The publication and replay commands share a non-pooled PostgreSQL
scheduler lock, persistent running-state checks, a bounded private
workspace and container reconciliation. Run only one scheduled job
at a time across both queues. Each command selects the oldest queued
job of its own type; operator supervision chooses between the two.
No HTTP process runs a worker.

The verifier restores each validated flat package asset directly from
the immutable publication inventory using verified object reads.
No archive extraction or media re-decoding per attempt. The original
revision, server-selected duration, exact gameplay hash, authoring
difficulty ID, rule versions, rate and seed bind the replay evaluation.
C++ revalidates the stage and computes all gameplay results. The server
checks the typed response and revision key count; no score math is
implemented in the persistence path. Active player and publication
visibility are checked before processing and again under transaction
locks at commit. A newer current revision does not invalidate an
already-issued attempt against the old published revision.

The score (grades, combo, accuracy, stars, PP, timing statistics,
histogram and versions) and attempt state verified commit in one
PostgreSQL transaction. A rejected replay has no score row. The
rank_approved flag remains false by default, including on ranked maps; see private rank moderation below.
GET /api/v1/attempts/{requestId}/score returns the verified result
only to its owner; unknown/unverified attempts return 404.
GET /api/v1/attempts/history lists the authenticated owner's verified
scores (including unranked and historical revisions), with immutable
publication metadata and bounded keyset pagination (limit 1..100,
default 50; after is the previous next attempt UUID). Orders performance
versions separately, PP descending, accuracy descending, attempt UUID
ascending. Unknown/foreign cursors return an empty page. No aggregate
online PP or public ranking is inferred.

Unexpected storage, worker, cleanup or DB failures retain the running
claim and block both job queues. After stopping the scheduler,
confirming no labeled containers remain and clearing both work
directories, recover explicitly:

```sh
dotnet run --project server -- replay-queue recover ATTEMPT_UUID /private/empty-stage /private/queue-input --reconciled
```

Recovery requeues or marks failed after three claims. The score insert
and verified state are atomic; a lost commit response cannot produce
a second score. No automatic ranked approval by default, cheat detection, or
distributed scheduling yet.

## Immutable revision delivery (private opt-in)

```sh
export Delivery__HttpEnabled=true
export LOCUS_OBJECT_ROOT=/private/objects
dotnet run --project server
```

An active authenticated player can GET /api/v1/revisions/{id}/package
to obtain the exact publication, set, server difficulty and authoring
difficulty identities, gameplay/manifest/chart/audio/archive SHA-256,
archive size, decoded audio duration and difficulty version.
The descriptor does not expose filesystem keys or client-selected paths.

GET /api/v1/revisions/{id}/package/archive streams the original archive
with exact Content-Length and X-Content-SHA256. The store verifies the
full digest before any successful binary response. No archive parsing,
worker launch, full-body RAM buffering or SQL transaction during the
transfer. The server rechecks visibility and active account after
opening the verified stream; an already-started transfer cannot retract
bytes already sent. The client must verify exact size and SHA-256
independently, validate the extracted package and compare the selected
authoring difficulty's gameplay identity before a safe local install.
A downloaded chart must not silently overwrite an edited local chart.

Published historical revisions remain independently addressable even
after a new current revision is published. Synthetic rows without a
durable package are not deliverable. If any revision of the same
publication is not published, its entire archive is unavailable (the
archive contains every difficulty). Withdrawal is not global
content-hash moderation across independent publications.

Both endpoints require locus.player and return no-store responses.
The initial single-process transfer limit is two concurrent downloads
globally, one per player, with a three-minute deadline including the
integrity check; excess requests receive 429. No Range requests, CDN,
signed URLs, distributed bandwidth quotas or automatic cache eviction.
Delivery remains disabled by default. Native WinHTTP verified streaming
to a private staging file is implemented. The portable client module
parses revision descriptors and installs validated archives into a
separate content-addressed store with immutable revision receipts.
The native account worker now orchestrates descriptor fetch, cache reuse,
streaming download and installation; native catalog UI is implemented,
and native gameplay entry are implemented.

## Current boundaries

SQL defines server IDs, ownership, published revision references, attempt
idempotency and verified-score records. Schema v2 adds operator-only
external identity bindings: exact case-sensitive (issuer, subject) maps
to a server player, with at most one binding per issuer per player. No
identity is linked by display name, email or a desktop ID. The API can resolve validated bearer tokens to these bindings; no production
identity deployment exists; Keycloak is selected for private development. The HTTP API defaults to read-only; opt-in authenticated ingress and the operator publication command create real
package-backed records. Schema v3 adds immutable package inventories and
revision links; synthetic developer records from v1 may lack those links.
Schema v4 adds the durable publication queue; v5 adds ingress reservations;
v6 extends attempts with issuance, rule versions and replay admission state;
v7 adds verification claims and full score statistics.
Scheduled private replay verification and atomic score persistence are implemented.
No public score approval workflow or web frontend yet.
Private filesystem blob storage is implemented; production S3-compatible
storage and lifecycle controls remain pending.
GET /api/v1/maps/downloadable is available with delivery opt-in and active
player authorization. Both map-list endpoints accept `q` (literal Unicode
substring, max 128 code points), `status=all|ranked|unranked`,
`minStars`/`maxStars`, `sort=id|stars-asc|stars-desc`, `setId`,
`limit` and `after`. The latter is the last returned revision UUID.
The anchor must still match the filter; an obsolete anchor gives an empty
page. Schema 20 adds indexed NFC/lowercase search across title, artist,
mapper and tags. Mapper/tags come from the validated worker protocol 2
manifest and are empty for old publications until republished. The
downloadable endpoint excludes synthetic and non-deliverable publications.
`GET /api/v1/maps/sets/{id}` returns common set metadata and at most
254 current deliverable difficulties, sorted by stars and UUID. No per-map
queries or unbounded catalog responses. Catalog pages do not guarantee
storage availability; exact download rechecks it. The client validates
and reads 50 entries per page via its account worker. Schema 22 adds optional publication thumbnails. The isolated media worker protocol 2 emits fixed 192×108 RGB24 pixels; the authenticated thumbnail route is publication-bound, checks current visibility, and serves exactly 62208 SHA-256-verified bytes. Older publications without thumbnails return no thumbnail until republished.

The native ONLINE screen is available from the signed-in Home account panel, with first/next pages, selected revision details, download and cancel controls. Verified cached revisions can launch from that screen; ordinary PLAY library integration is separate W8.3 work.

The portable client can now prepare an owned extraction lease with exact
revision identity and authoritative chart bounds. The desktop activation
adapter compares decoder duration before committing chart/audio state.
The ONLINE screen uses both for gameplay, with explicit retry of ambiguous issuance. Online results are submitted through the durable replay outbox; local-only history remains a separate identity domain.

The client attempt issue contract now supports authenticated bounded JSON PUT,
cryptographic request IDs and strict immutable receipt validation. An issued
receipt is required for launch; expired or consumed attempts cannot restart.
The account worker now prepares the revision, refreshes when due, issues
an attempt, and offers a one-shot owner-bound launch lease. Explicit retry
retains the exact request UUID after ambiguous issue errors. The worker
persists the immutable owner/origin attempt journal before issuance, with an
exclusive lease during playback. Recovery reconciles an unfinished request
on restart or account return, preferring durable local replay data; otherwise
it abandons the unused attempt idempotently. QUEUE reports recovery errors.
No transport-level automatic retry is performed.

Portable replay outbox records now persist the issued attempt and exact LOCREP04 bytes with SHA-256, separated by API origin and owner. Reopening validates the envelope; only a matching durable server receipt permits removal. Authenticated binary PUT and GET-before-upload reconciliation are implemented in the native transport and Windows backend adapters. Gameplay capture and worker scheduling now save completed live traces on the account worker and resume owner-scoped uploads after login. Result presentation distinguishes local persistence, server acceptance and verification. While Results is open, the account worker reconciles the accepted attempt and replay digest, then retrieves the verified score and presents authoritative PP, grades and timing statistics with separate rank approval. Leaving Results stops that watch; historical online results are available through the native ONLINE / SCORES tab. The native QUEUE tab shows pending replay UUIDs and last observed status, supports manual reconciliation and confirmed local discard without mutating server scores. Interrupted or invalid upload bodies now consume one of three reservations; before expiry the same immutable digest and length can be retried. Retained bytes are counted once, and the original attempt remains the only score identity. Terminal verifier failures and exhausted upload budgets remain terminal. After an API crash, operator reconciliation with all API writers stopped is still required.

The online catalog now offers all non-assisted core modifiers and fixed rates from 50–150%, with the same conflict rules as local play. Server issuance remains authoritative for the frozen rate, flags and Random seed. Catalog difficulty stars are NM values.

Next: aggregate online profile and leaderboards; server attempt
issuance before gameplay, and durable account-scoped submission retries.

CI builds the actual C++ executable and .NET service, exercises concurrent
fresh migrations, a v1-to-current upgrade, invalid history rejection and identity
constraints on PostgreSQL, and checks the operator process bridge and HTTP
visibility/ranking/pagination, real TLS discovery, invalid JWT rejection and
active-player authorization. Authenticated ingress tests cover streaming,
pre-body reservation, owner isolation, quotas, digest mismatch and the
real scheduler. Delivery tests cover real JWT, exact old/new archive bytes,
withdrawal and missing/corrupted objects. Publication CI uses real workers and tests
retry identity, account isolation, rollback and catalog visibility. CI also exercises the actual imported Keycloak
realm, browser-form authorization code with PKCE, provisioning rollback,
ID-token rejection and refresh rotation. The local game has no network dependency.

### Global ranking V1

An indexed PostgreSQL materialized view stores the weighted aggregate of each active player's best positive approved score per stable difficulty, across active ranked competitions only. Top 100 contributions decay by 0.95, no bonus; round total PP to six decimal places, ties by player UUID. API reads only the bounded projection and live active identity. After eligibility changes run `dotnet run --project server -- refresh-ranking` (or stand.sh refresh-ranking). Concurrent refresh and its timestamp commit together; failures preserve the previous snapshot. Withdrawn approvals/maps can remain in the last snapshot until refreshed. Do not expose publicly until a moderation/refresh workflow exists.

### Private rank moderation

`ranking revision UUID rank|unrank [REASON]`, `ranking score UUID approve|publish|revoke [REASON]` remain private operator commands, now audited. The API also supports independently authorized ranking reviews; see [moderation](../docs/MODERATION.md). Projection updates are incremental and transactional. `LOCUS_PRIVATE_AUTO_RANK=1` is private test policy only; never proof of human play.

### Private API request diagnostics

The API emits JSON console events. `Locus.Http` event 1000 records method
(from a fixed set), matched route template or `(unmatched)`, HTTP status,
elapsed milliseconds, server request ID and cancellation state. It does not
include the actual URL, query, headers or body. Default verbose hosting
request logs and duplicate endpoint execution logs are suppressed. This
is a request-completion log, not a complete security audit of every framework
or exception diagnostic. Keep production log access restricted and review
other log categories before public hosting. ASP.NET Core/.NET built-in
metrics are available to local diagnostic collectors; no public metrics
endpoint or additional network service is enabled.

### Unsuccessful raw retention (private)

`object release-raw [--apply]` previews or processes at most 256 records per
category. Retryable map requests expire 72 hours after initial creation;
retryable replay attempts expire at their original deadline. Expired
retries become terminal failed receipts. Failed/rejected raw references
remain protected for seven days after terminal transition, then can be
released without deleting their immutable digest, UUID or receipt.
Existing failed replay rows start their grace at migration. Verified score
rows (including legacy), successful publications and all package assets
remain protected. Release only changes raw quota/reference accounting;
ordinary quarantine/sweep separately checks all remaining references.
No public legal/account erasure policy is implied.

The scheduler runs bounded raw expiry/release on startup and hourly between
jobs (busy root retries after 30 seconds). It never moves/deletes objects.
Map retries older than 72 hours cannot reserve a new writer even before
maintenance runs. Queue timing schema 33 records actual queued/running
transitions, resets queue timing on recovery, and leaves pre-migration
timing unknown. Worker stderr emits a jobCompleted JSON event with kind,
job ID, terminal state or interrupted, executionMs (including input,
worker and commit), and queueWaitMs (nullable). CLI stdout receipts are
unchanged. Queue status uses actual queued/running transition timestamps;
other state timestamps are receipt age rather than exact transition age.

### HTTP resource boundary (private single API process)

The API limits concurrent requests (64), token-bucket ingress (512 tokens/s,
1024 burst), TCP connections (128), HTTP/2 streams (32 per connection) and
header/body budgets. No waiting queue or untrusted-key partition exists;
the global gate runs before JWT validation and database authorization.
Saturation returns 429 with Retry-After: 1. GET /health/live bypasses
request admission (not the transport connection limit); readiness does not.
Configuration keys Limits__ConcurrentRequests, Limits__RequestsPerSecond,
Limits__RequestBurst, Limits__Connections are bounded startup integers.
These are private defaults, not a measured public capacity promise.
Binary ingress retains its exact per-endpoint body limits; all other
requests start at 64 KiB. This is not a distributed/per-client denial-of-
service solution: deploy a trusted edge, rate/bandwidth control and real
service isolation before public hosting. Never trust arbitrary forwarded IPs.

`queues check` returns the aggregate queue/capacity snapshot, Linux host
load and memory readings, and alert codes. Exit 0 means no threshold
violation; exit 2 means an alert; operational failure exits 1. The default
queue-age alert is 300 s and running-age alert 540 s; bounded integer
overrides LOCUS_MONITOR_QUEUE_SECONDS and LOCUS_MONITOR_RUNNING_SECONDS
allow a measured private deployment budget. An unknown pre-migration
queued/running timestamp or clock skew is visible, not reported as zero.
Capacity alerts when less than one maximum blob fits beyond the configured
reserve. Host memory below 256 MiB is an alert; host load is observational
(not normalized to a container CPU quota). Ranking refresh timestamp is
reported, not treated as lag when no score changes. External monitoring
must poll this probe and route alerts; no public endpoint or notification
service is introduced.

### Closed-beta invitations (W12.1)

Registration is off unless Registration__InvitesEnabled=true. Create the
user in the configured Keycloak realm, then run `invitations issue SUBJECT
NAME` locally. The seven-day invitation is bound to the exact issuer and
subject, not email or a client-supplied identity. The reserved handle
policy is 3–24 ASCII letters/digits/underscore, case-insensitive uniqueness
at creation. A handle conflict is 409; an unconsumed invitation can be
reissued with another name or revoked. Explicit desktop interactive PKCE
sign-in redeems an invitation when /me and own status deny an unlinked
identity. Refresh and restore do not create accounts. Redemption atomically
creates the player, binds the subject and consumes the invitation. Retries
return the same active profile; suspended or unlinked consumed identities
cannot create a replacement. No password, email, invite secret or Keycloak
admin credential reaches the API. Real Keycloak CI covers first login of
the second invited user. Public self-registration, SMTP and recovery are
not enabled by this change.

### Publication rights declaration (W12.2)

New authenticated publication PUTs require the exact query parameter
rights=1 in addition to the base/set precondition. Native editor confirmation
states that approval declares permission to distribute the complete saved
pack including music, artwork and charts. The first reservation freezes the
declaration version with owner, digest, length, UUID and creation time.
Missing/unknown/duplicate versions fail before body admission; a legacy
UUID cannot acquire a new declaration by retrying. Receipt rightsVersion
is 1 for new HTTP jobs; 0 identifies pre-declaration/trusted operator history.
No existing content is retroactively certified. Operator imports and old
published content require separate review before public hosting. Local
publication-outbox metadata is v2; v1 is rejected rather than silently
redeclaring rights. Preserve old pending archives and reconcile their UUID
with the private operator before starting a new explicitly confirmed job.
This technical confirmation is not proof of rights or approved legal terms.

### Private data-subject request workflow

Signed linked identities, including inactive users, may GET
/api/v1/account/privacy and PUT /api/v1/account/privacy/export or
/deletion with {expectedVersion,confirm:true}. The current snapshot is
the latest request per kind; null means none, version 0 for creation.
One pending request per kind, serialized by player row and generation.
Exact pending retries return the same receipt; stale versions conflict.
Resolved kinds have a 24-hour repeat cooldown. This private request queue
is not exposed to moderation capabilities or public profiles.
Operators use `privacy list [AFTER]` (50 pending rows per page) and
`privacy resolve ID fulfilled|declined` only after independently
verifying the data-subject process and securely communicating the outcome.
No password, email, reason text or export content is stored here.
Fulfillment is an operator attestation, not automatic export, erasure,
deactivation or proof of legal compliance. Requests and their terminal
history survive restart. Account erasure, secure data delivery, provider
data/recovery and deadlines require operator processes before public beta.

Desktop HOME / ACCOUNT DATA opens the native request panel for a signed-in
player. The player explicitly requests export or deletion and refreshes
receipt state; a failed write never triggers automatic replay. The
operator still delivers or dispositions the request separately. The API
allows inactive linked identities; the current native client does not
keep a gameplay session for them, so provide a separate verified support
route before beta.

For a pending export request, the trusted Linux operator can run
`privacy export REQUEST_UUID /absolute/private/review.json`.
This creates a new 0600 file in an existing owner-only 0700 directory,
with atomic no-replace publication and SHA-256/byte-count receipt.
The read-only repeatable-read snapshot explicitly selects account data,
linked identities, own invitations, capabilities, map/publication
metadata, attempts, original/effective verified scores, ranking,
authored reports and privacy request history. It excludes credentials,
provider-held data, internal moderation evidence, other users' reports,
raw packages/replays and storage paths. Review authored text and target
IDs for third-party data before secure delivery. This is a metadata
draft, not a complete legal export or automatic fulfillment; the operator
must review remaining categories separately. Bounded to 100k rows and
64 MiB with no silently truncated successful output; larger requests need
a separately reviewed export path. Keep outputs outside the repository,
object store and logs; remove them according to operator retention policy.

### Read-only maintenance

Start the API with Maintenance__ReadOnly=true and optionally
Maintenance__RetryAfterSeconds (1–3600, default 120). All mutating methods
under /api/v1 return 503 and Retry-After before JWT/database authorization
or body admission, including future routes. Authenticated reads, /me,
catalog and health remain available. GET /api/v1/service is public,
non-cacheable and reports mode/retryAfterSeconds; /me reports serviceMode,
which the native HOME account view displays at login/refresh. New invited
users see maintenance if registration is paused. The gate is startup
configuration, not a transactional quiescence guarantee: drain/stop API
and scheduler before offline backups or migrations. Worker commits,
operator CLI and deadlines are unaffected. No public admin toggle.

The foreground `queues run STAGE INPUT` supervisor handles Linux SIGTERM
and Ctrl+C as drain requests. It stops admitting new work after the current
operation and preserves the existing eight-minute job deadline and cleanup
budget. The startup event {"state":"supervisor-ready"} follows workspace
reconciliation. A forced kill is still recoverable by the next supervisor
under the existing exclusive workspace/database fences; no running claim
is cleared merely because a signal arrived. A service manager must allow
at least nine minutes for stop before escalating to SIGKILL.

A controlled deployment can require a dedicated object filesystem via
LOCUS_OBJECT_VOLUME_MAX_BYTES (positive decimal bytes). Only an exact,
exclusive ext4/XFS mount root with rw,nosuid,nodev,noexec and no nested
mounts or aliases is accepted; total capacity must fit the configured
ceiling and leave room for one maximum blob beyond the reserve.
Ordinary private development may omit the setting. The filesystem
provides the real physical quota for all object states; existing
allocation fencing and fallocate enforce admission without scanning.

Schema 37 persists the selected rootful/rootless scheduler profile.
A mismatching profile cannot claim jobs or reconcile scratch/running
state. Existing databases with historical claimed jobs bind rootful;
fresh databases bind the first scheduler profile. Changing profiles
requires the trusted operator to stop the old daemon/worker processes,
reconcile all old labeled containers and running claims, and verify
new clean workspace/daemon. Only then run
`queues rebind-daemon STAGE INPUT OLD_MODE --offline` under the new
profile. The command fences both scratch directories and database,
refuses any running job, and checks the expected old profile.
It does not prove old-host shutdown: --offline is an explicit operator
attestation. Never use it to bypass interrupted-job recovery.

### Separated object store

The private stand uses the original direct FileBlobStore. For a controlled
deployment the HTTP layer may instead use a local immutable object broker
through IIngressBlobStore, with a different OS UID. The storage owner
runs `blob-broker` and the scheduler; the API runs under a separate UID
with read/traverse permission on the 0750 root inode only. The broker
socket directory is 2750 and the fixed blob.sock is 0660. Shards remain
0700 and objects 0400. See ../infra/release/README.md for provisioning,
environment settings, migration and acceptance constraints.

All existing SQL admission, quotas, digest checks and reference
finalization remain in force. The API's shared kernel lock lives across
the entire upload reservation even if the broker disconnects. The broker
has no public listener, SQL dependency, deletion or worker operation.
`blob-client check` verifies local socket and root identity; trusted
diagnostic put/verify operations use the same streaming client. The
explicit separated profile fails startup without a broker and reports
unready during an outage. This is a private service boundary, not a new
game protocol or storage format.
