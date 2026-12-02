# LOCUS — Online architecture and preparation

**Status: private online product slice; public service remains planned.** The desktop game remains local-first. The private stand implements native sign-in, publication, catalog/download, verified play, score history, profiles, ranked and unranked map leaderboards and global Ranking V1. Public self-registration is intentionally disabled. Versioned production identity, edge, runtime isolation, backup and candidate configuration exist; a public deployment and production acceptance are not yet completed. This document describes architecture and current boundaries; [ROADMAP.md](https://github.com/vaphe1ka/LOCUS/blob/main/docs/ROADMAP.md) is the single active plan, and [OpenAPI](../protocol/openapi.yaml) defines HTTP contracts.

## 1. Shared core and trust boundaries

| Existing contract | Reuse | Gap before online use |
| --- | --- | --- |
| `locus_core` / `LOCUS_BUILD_APP=OFF` | Portable chart parser, exact timestamps, judge, mods, replay codec, Difficulty V7 | Portable score verification entry point implemented; authoritative package validation and server attempt issuance and scheduled score verification implemented |
| Song Set ID + difficulty ID | Stable local identity through rename/copy/import | Server-owned published IDs, ownership and revision mapping |
| `ChartGameplayRevision` | Detect changed gameplay within local history | Local fingerprint is unchanged; SHA-256 publication content descriptor binds effective chart and exact audio bytes, not ownership |
| Results v3 + LOCREP04 | Immutable summaries and separate replay data | Portable local result model, persistent local player ID and random 128-bit attempt ID implemented; authenticated server identity is separate; private attempt and submission API and native integration implemented |
| `.locuspack` | Portable package with shared audio, metadata, optional background and charts | Portable structural validation shared with desktop; full media inspection and private immutable publication implemented; private authenticated ingestion and initial quotas implemented; production quotas pending |
| Async catalog/history | Cached, cancellable off-frame data loading | Native bounded network I/O, paging, cancellation, session ownership and durable replay retries implemented |
| Local file transactions | Protect local edits and recoverable import | Not a server persistence layer; Windows-only chart/byte I/O and local paths must not leak into API |

Read [architecture](https://github.com/vaphe1ka/LOCUS/blob/main/docs/ARCHITECTURE.md), [chart format](https://github.com/vaphe1ka/LOCUS/blob/main/docs/CHART_FORMAT.md),
[results](https://github.com/vaphe1ka/LOCUS/blob/main/docs/RESULTS.md) and [song sets](https://github.com/vaphe1ka/LOCUS/blob/main/docs/SONG_SETS.md) for current contracts.
The Linux core CI does not build the desktop storage targets. The portable
`EvaluateCompletedReplay` entry point in `core/score_verification.h` derives
counts and statistics from a completed trace and requires the caller's
trusted chart offset. Local replay validation uses this same entry point.
It does not authenticate a submission or decide ranking eligibility.
The portable `locus_package` target builds the same ZIP reader/writer, manifest codec and staged package validator as the desktop import path. It validates bounded JSON and archive structure, shared audio references, unique chart IDs, effective timing and image signatures. It does not decode audio or fully decode images, and never publishes to a server.

## 2. Deployment and ownership

Start with a modular monolith. Game client and website share one versioned
HTTPS API; the service owns authentication, accounts, publication, score
submission, rankings, moderation and job scheduling. PostgreSQL is the
source of truth for relational records. The private Linux content-addressed
blob store holds immutable packs, audio, artwork and replay blobs;
S3-compatible production storage remains a future option. Background
workers validate submissions and calculate derived scores via the exact
same pinned C++ core used by the desktop client. Do not reimplement the
judge or difficulty formula in JavaScript or C#.

Implemented backend stack: ASP.NET Core (.NET 10), PostgreSQL, Npgsql,
Keycloak, isolated C++ verifier/media workers and Docker for local development.
A browser frontend remains optional future work. Native Windows HTTPS uses WinHTTP and the OS TLS trust store; Choose a simple authenticated
process boundary for the C++ worker first; benchmark before adopting FFI,
a new service or another language. No Redis, Kubernetes, microservices or
persistent socket connection are necessary for the first vertical slice.

Repository boundaries (a web frontend is not implemented):

- `src/core/`: portable deterministic rules and validation, no HTTP, OS
  UI, account or storage dependencies.
- `src/app/`: local desktop state, transport, storage, network adapter.
- `server/`: API and persistent server-domain model.
- Future browser UI would consume the same API, not implement a second scoring engine.
- `protocol/`: versioned OpenAPI contracts and generated/validated DTOs.
- `infra/`: reproducible local and deployed configuration; no secrets.
- `workers/`: isolated validation/calculation entry points.

The production private worker uses [internal protocol 2](../workers/README.md) builds `locus_worker` in core-only CI, inspects a staged package and derives a score from an exact expected gameplay digest and replay. It requires independently decoded audio duration and expected attempt settings from the server orchestrator. The [private backend](../server/README.md) now provides explicit SQL migration, a versioned HTTP API and operator-only C# process adapter. The optional JWT bearer resource-server boundary authenticates pre-provisioned players; a private Keycloak realm and operator provisioning command are implemented; isolated media preparation, durable private object storage and operator-only transactional publication are implemented. Private authenticated map/replay ingestion and server-issued attempts are implemented; scheduled verification and atomic score persistence implemented; private operator ranking approval is implemented; production deployment and public moderation are pending.

Do not create empty directories or abstract repositories for hypothetical
consumers. Extract actual boundaries as the first vertical slice requires.

## 3. Identity, revisions and immutable data

Keep local authoring IDs separate from server-issued identities. A locally
imported setId is a merge key, never proof of online ownership. A local
difficulty ID survives rename; a copied difficulty has a new identity.
Server ownership comes from the authenticated account and permissions, not
an uploaded manifest's mapper string.

Conceptual relational model (actual schema is in `server/Migrations/`; moderation audit and some aggregate projections are planned, not current tables):

| Entity | Important fields / constraints |
| --- | --- |
| User | Server user ID, unique normalized username, account state |
| SongSet | Server ID, owner, publication state, metadata |
| Difficulty | Server ID, parent set, stable association with authoring ID |
| PublishedRevision | Immutable chart/timing/media references, cryptographic digests, format/version, publication time |
| Attempt | Server score ID, user ID, revision ID, exact rate/mod settings/seed, rule version, server receipt time, replay reference, verification status |
| DerivedPerformance | Attempt ID + performance formula version, difficulty version, derived PP |
| BestScore | Unique player/revision/leaderboard category, reference to verified attempt |
| PlayerStats | Rebuildable projections (PP, play count, accuracy, rank) |
| ModerationEvent | Subject, decision, actor, timestamp, reason and audit trail |

The portable `DescribePackageRevision` computes SHA-256 for exact manifest,
audio, optional artwork and chart bytes, plus per-difficulty gameplay content
hashes from the effective shared timing, canonical version-1 little-endian word
stream and exact audio SHA-256. Metadata-only chart renames change the raw
file hash, not the gameplay hash. The caller owns immutable private staging;
this descriptor is not a server-issued revision ID. The implementation uses
pinned MIT PicoSHA2 and streams files in bounded blocks.
Use these digests for content addressing, never authentication. Bind effective chart, authoritative
shared tempo map and audio content to a published revision. Do not confuse
the existing local gameplay fingerprint with a security hash. Metadata
changes need not invalidate comparable gameplay; define that policy
explicitly. Keep old revisions accessible for historical replay and
recalculation. No file paths or mutable array indexes in server IDs.

## 4. Scores, verification and PP

A completed eligible offline PLAY run is saved locally independently of network state. An online run instead uses the original authenticated owner's replay outbox; it never creates an offline result. The portable
`BuildCompletedRun` constructs an eligible local attempt snapshot; `RunResultsStore`
assigns local persistence identity and time. `locus_result_model` has no filesystem
dependency. Its local IDs and historical fields are not online API identities.
The private authenticated attempt API binds an owner-scoped request UUID to
an immutable published revision, rate and flags before play; the server issues
its own attempt ID, random seed where applicable, rule versions and a deadline.
The replay upload uses the same request UUID and bounded raw replay bytes. The local summary is
a claim, not authority. The server obtains the chart and offset from its
immutable revision, validates supported format/rules/mods, reconstructs
grades and statistics with the portable judge, and computes performance
with server-selected versions. Client-provided stars, accuracy, PP,
username, timestamps and eligibility are not trusted.

Important gaps in the current scoring trace:
- It records judge operations in dispatch order with calibrated song
  seconds, not raw device input, key releases, monotonic wall-clock
  timeline or original pause/seek history.
- Replay offsets, timestamps and operation ordering are untrusted. Bind
  offset to canonical timing, bound timestamps and event counts, reject
  impossible state transitions under a defined submission policy. A
  Finish operation must not substitute for verification of a completed
  attempt. Do not sort existing events to hide invalid order.
- A fabricated perfect input trace can still be mathematically valid.
  Replay verification is not anti-cheat. Server-issued attempts and
  replay anomaly analysis mitigate some abuse but cannot prove human
  input on an untrusted client.
- Rate/mod eligibility is separate from local score eligibility.
  Define a ranking policy for HT/DT, EZ/HR, HD/FL, MR/RD, SD/PF,
  calibration and allowable presentation settings before opening
  competitive leaderboards. Autoplay, TEST, spectator and failed
  attempts never become ranked submissions.

Keep all verified attempts and original replay blobs independent of derived
PP. Difficulty V7 measures physical execution; READ stays diagnostic and
has zero ranking weight. [Performance V4](https://github.com/vaphe1ka/LOCUS/blob/main/docs/PERFORMANCE.md) is now a provisional pure calculation from
validated difficulty, actual grades and explicit mods. Local Results shows
PP and an owner-scoped best-score projection exist. The desktop scans committed summaries in a background worker and displays a compact Home profile; a dedicated, paginated local profile displays the same best-score projection. Calibrate the constants before competition. Store calculator versions and support
deterministic recalculation without overwriting source attempts.

Use a durable outbox for eligible submissions with bounded retries and
idempotency scoped to the authenticated user. Never transfer a previous
local user's history to a newly signed-in account automatically. Offline
runs remain local unless an explicitly defined verification/eligibility
policy accepts them; reconnecting must not silently grant ranked status.
Verification and leaderboard/PP projections must be transactional or
recoverable and rebuildable from verified attempts.

## 5. Accounts and native network integration

Desktop remains playable while signed out or the service is unavailable.
A local profile identity and authenticated server user ID are distinct. The desktop currently loads or creates one default local player in `player.json` and scopes result storage/history/replay access to that owner for the entire process. Result v3 records carry `playerId` and a random 128-bit attempt ID. Old unowned results remain on disk without migration. A future switcher must freeze the owner at launch, cancel old history requests and recreate the owner-scoped adapters; the local history owner does not change on online sign-in.
Scope history, cached account data and queued submissions to the correct
owner. Account switching cannot change the owner of an in-flight attempt.

Schema v2 stores exact case-sensitive external (issuer, subject) bindings to
server player IDs. The pair is unique and a player has at most one binding
per issuer. Validated access-token-to-active-player resolution and the private /api/v1/me
route are implemented using Microsoft JWT Bearer and HTTPS discovery/JWKS.
The resource server requires RS256, exact issuer/audience, access-token type
at+jwt and delegated locus.player scope. Private routes deny by default;
public reads explicitly opt out. Operator provisioning creates a new player and identity atomically; a private
[Keycloak realm](../infra/identity/README.md) supports S256 PKCE and rotating
refresh tokens. Native/browser login integration is implemented; production account
lifecycle remains pending; never link by email, nickname or a local player ID.

The native OAuth module now generates independent 256-bit verifier, state
and nonce values using Windows CNG, computes the S256 challenge and validates
bounded loopback callback targets against the pending state and exact issuer
(RFC 9207). The portable callback parser and RFC 7636 test vector have CTest
coverage. The Windows listener now exclusively binds an ephemeral IPv4 loopback port,
accepts a bounded single HTTP GET callback with exact Host/state/issuer,
and closes on completion, cancellation or deadline. Invalid requests do
not consume the pending flow. A separate WinHTTP HTTPS adapter binds each reusable session/connection to a
trusted origin, requires TLS 1.2 or newer, verifies certificates and revocation,
disables redirects, cookies and automatic authentication, and bounds response
headers/body. The private slice uses direct connections (no WPAD/proxy).
Synchronous calls are for the network worker only: per-phase timeouts and
cooperative cancellation between calls, not a hard asynchronous abort.
The account protocol validates discovery metadata (exact issuer, same-origin
HTTPS endpoints, S256 and response issuer), constructs
code/refresh/revocation forms and parses bounded strict JSON. The Windows
browser flow opens the system browser, waits for a validated loopback code,
exchanges it once and accepts identity only from HTTPS GET /api/v1/me.
This native flow deliberately requests OAuth locus.player without openid;
it does not consume ID tokens or locally decode identity from access tokens.
A future OIDC consumer must validate ID tokens separately. A single sleeping session worker now owns the volatile credentials,
interactive login, scheduled refresh and explicit logout/revocation. UI
snapshots carry no tokens; sign-out clears the visible identity immediately
and late operations cannot restore it. Rotation must return a new refresh
credential and the same server player; ambiguous refresh failures require
a new sign-in rather than retrying the possibly consumed token. Revocation
is best effort and unconfirmed remote revocation is exposed separately.
Process shutdown cancels and joins the worker without remote logout.
Replay persistence, the owner-scoped submission queue and live score polling
are grouped in the account replay delivery implementation
(`account_replay_delivery.cpp`). They retain the same mutex, worker, refresh
priority and cancellation policy; logout resets visible delivery state but
never discards an unsaved trace.
Catalog, map downloads, publication and public/private read operations now
share a single admission predicate and content dispatcher (`account_content.cpp`).
The account worker retains refresh priority and runs exactly one operation per
iteration, releasing its mutex during network work and rejecting stale replies.
The two-stage attempt/lease state machine is isolated in `account_launch.cpp`.
It owns preparation, immutable issuance, retry, lease expiry and deferred
resource disposal; the session loop only schedules one stage and retains
credential ownership. The ONLINE screen and live results each consume one
coherent account snapshot per update. Shared immutable page payloads are not
copied, and gameplay does not poll account presentation state every frame.
Result presentation validates the replay save, submission and verified score
against the same player and request identity.
Windows Credential Manager now stores only the refresh credential and
expected server player ID under a target scoped to issuer, API origin and
client ID, with local-machine (non-roaming) persistence per Windows user.
A global per-user mutex held by the account worker excludes concurrent
session owners across instances. A stored token is removed before refresh;
the new credential is written only after successful server identity checks.
Ambiguous failure or interruption can require new login; no refresh replay
or fallback to plaintext. Explicit logout deletes the local record before
attempting remote revocation. BeginRestore is asynchronous and validates
the restored player through /me. Windows desktop startup wires restoration
and a separate Home online account control when LOCUS_ONLINE_ISSUER and
LOCUS_ONLINE_API are explicitly configured. No configuration means no
online worker or requests. The native menu uses a credential-free action model; the local profile
remains independent.
Normal process exit retains the last committed refresh credential unless
an explicit logout is pending; shutdown then still attempts local deletion.

Use browser-based native OAuth authorization with PKCE and a
supported redirect mechanism; do not collect account passwords inside
the game. Use short-lived access credentials, OS credential storage for
refresh credentials, TLS, explicit sign-out/revocation and server-side
authorization on each private operation. Browser sessions use secure
cookies and CSRF protection as applicable. Never log credentials or
include them in diagnostic ZIPs.

One network owner handles timeouts, cancellation, backoff, request
correlation and connection state. No blocking network call in the
render, input, audio or judgement loop. Results and catalog presenters
consume immutable snapshots; a stale response cannot overwrite a newer
selection or account session. Keep remote catalog entries distinct from
installed charts; downloads become local installs only after validation.

## 6. Map publication and delivery

Upload flow: authenticated request -> private staging -> bounded validation
-> worker calculation -> immutable revision -> moderation/publication.
Packages are untrusted input. Validate archive structure/paths, counts,
compressed/expanded byte budgets, exact reads, duplicate names/IDs,
manifest, chart JSON, effective shared timing, audio duration and media
decoding. Restrict worker privileges, CPU, memory, runtime and temporary
disk; isolate media decoding. Fail atomically without publishing partial
revisions. Verify content digests before installing downloads; rate-limit
uploads/downloads and enforce per-account quotas. Do not reuse the local
merge behavior to overwrite a published immutable revision.

Private authenticated delivery is implemented by exact revision UUID:
metadata includes the immutable archive digest/length and gameplay/asset
identities, and a bounded streaming endpoint returns the original archive
only after store integrity verification. Historical published revisions are
addressable; a withdrawn sibling blocks the whole publication archive.
The native WinHTTP adapter now supports verified binary streaming to a
new, exclusively opened private staging file, using a 64 KiB buffer and
incremental Windows CNG SHA-256. The expected size/hash must come from
the separate authenticated descriptor. It rejects missing, duplicate or
mismatched identity headers, compression, redirects, partial HTTP status,
short/oversized bodies and corrupt content. TLS settings are shared with
the existing account transport. The incomplete file is marked for deletion
by handle; successful verification flushes and clears that disposition.
The caller owns trusted private staging paths and must reconcile any
crash leftovers before using them. Cancellation is cooperative around
bounded synchronous WinHTTP calls; no UI thread I/O. The 180-second
deadline matches the initial server transfer budget.

The portable online revision module strictly parses the authenticated
13-field descriptor, rejects unexpected/duplicate fields, unsupported
difficulty versions and mismatched revision UUIDs, and constructs API
paths only from validated UUIDs. Its local store is separate from Songs
and scoped to one trusted API origin by the caller. Original archives are
stored once per SHA-256 under packages/; revision UUID receipts under
revisions/ bind server and authoring identities, exact hashes, duration
and rule version. The installer verifies bytes, uses the existing bounded
archive extractor and recomputes manifest, chart, audio and effective
gameplay hashes before atomic no-replace commits. Historical receipts
are never overwritten; multiple difficulties can reuse an archive.
No persistent duplicate extraction is kept. Materialization into an
exclusive empty playback stage revalidates the archive and selected
difficulty before returning validated chart objects. Normal failed
installations leave no new receipt; a complete unreferenced blob or
crash-leftover staging directory can remain. This is not protection
against an attacker controlling the local account/filesystem, and no
power-loss durability or filesystem-enforced quota is claimed. Archive admission is bounded to 8 GiB and 4096 archives per origin with a free-space reserve, under an exclusive per-origin transfer lock. Verified temporary archives are adopted rather than copied again. Client cache GC and broad desktop/server decoder parity remain unverified; activation checks the selected audio duration. The
account worker now accepts a single typed map-fetch operation for
its active player. It prioritizes due credential refresh before
starting a queued fetch; a long download can defer refresh until
completion. Each request obtains current authorized metadata even
on cache hits, downloads missing bytes via the trusted API origin,
and commits through the immutable installer. The cache namespace
is SHA-256 of the normalized HTTPS host and port under Online/.
No bearer, arbitrary URL or filesystem target is supplied by the UI.
Cancellation and logout invalidate results, and normal temporary
files are cleaned; a commit already in progress may leave verified
shared cache content. HTTP authorization errors and rate limits
surface without an automatic retry. Explicit DOWNLOAD persists one exact pending revision descriptor per authenticated player and origin before transferring archive bytes. Recovered requests start paused; retry reauthorizes the same immutable identity, discard removes only the request, and logout clears the visible queue without deleting the durable request. Transfer progress distinguishes resolving, downloading and verifying. The archive-digest keyed derived inventory (V2, rebuilt from V1) lists every difficulty with compact local rating metrics, local replay fingerprint and set search metadata. Existing origin stores can be discovered offline without account credentials; invalid origins are isolated. It records server revision IDs only for matching receipts. Missing inventory is rebuilt from verified content under the origin transfer lock. Offline preparation uses a separate lease type, revalidates the archive and selected gameplay, and never authorizes an online attempt. PLAY now includes a read-only projection of downloaded publications, including signed-out/offline starts. Local history is scoped to the origin and immutable publication, and cannot become an online score. Modified ratings share one extraction per pack. Menu preview and direct online launch/update controls for these entries remain pending. Existing authored Songs are unchanged.
The authenticated downloadable catalog uses the same publication visibility
predicate as archive delivery. Schema 20 stores validated mapper and tags
on immutable publications and the current set projection; older snapshots
have empty credits/tags until republished. A maintained NFC-normalized,
case-folded-by-database-lower search projection has a partial PostgreSQL
trigram GIN index. Literal substring matching escapes SQL LIKE wildcard
characters; filter/sort fragments are allowlisted and input values bound.
Rank and star filters use indexed current rows. Sorting uses revision UUID,
or stars plus UUID as a unique tie breaker. The next cursor is the final
revision ID, resolved against the same filtered query in one statement;
a vanished or no-longer-matching anchor returns an empty page. Pages are
live, not a cross-request database snapshot.

The native worker reads bounded pages of 50 entries, validates exact schema,
ordering, filters and advancing cursors, and publishes immutable shared
page snapshots. New searches clear previous results and supersede active
requests without blocking the render thread or resetting a cancellation
token still in use. Next-page requests preserve their query. Logout clears
the query and page. Selection binds the visible page generation and revision
UUID rather than a mutable row index. Authenticated set detail returns all
current deliverable difficulties (bounded to 254), publication identity,
size, mapper, publisher and tags in one response; common metadata is not
duplicated per difficulty. Fresh metadata is still required before download
or attempt issuance. Schema 22 binds an optional 192×108 RGB24 thumbnail digest to each publication. The isolated media worker protocol 2 produces fixed-size pixels; the authenticated endpoint rechecks current visibility and verifies the object. The client verifies exact length and SHA-256, then uploads raw pixels to the GPU. Missing thumbnails (including older publications) have a fallback; the client never decodes arbitrary thumbnail image files.

The native ONLINE RmlUi screen is accessible from the signed-in Home account panel. It shows search, status and star filters, ordering, first/next navigation, selected revision and full set details, download progress, cancellation and pending-download retry/discard.

The presenter uses immutable page snapshots, escapes remote text, and binds selection to revision UUID and page generation. Leaving the screen cancels pending operations.

Local Songs and editor remain separate.

The ONLINE screen can launch a verified attempt; a fallback online browser is not implemented.

The authenticated preparation pipeline can now retain a move-only lease of the validated extraction during installation, instead of extracting the archive again.

Only the selected effective chart and immutable revision identity survive in memory; stage ownership is explicit, and normal destruction removes the stage. Preparation validates chart bounds against server milliseconds.

The existing library activation transaction is shared with the online adapter, which rejects desktop decoder duration mismatch greater than 1 ms and checks actual note coverage before changing the current chart/audio.

This is a conservative decoder parity gate, not a claim that all MP3 decoders agree. Device calls remain on the device owner thread.

The application takes the authenticated launch lease before asynchronous encoded-audio and pitch-decoder preparation.

Only the current authorized preparation can commit on the device owner thread. Cancellation/logout retain the lease until its reader drains; active gameplay returns it for cleanup after stopping audio and clearing artwork paths.

The client attempt protocol now constructs a bounded authenticated JSON PUT with a CNG UUID v4 idempotency key and immutable request settings. It validates all 16 receipt fields, canonical UUIDs, exact revision/gameplay hash/duration/rate/flags, current rule versions, UTC lifetime and server seed, and accepts only an issued receipt without replay for launch. Consumed/expired receipts are never launchable.

Requests do not retry automatically; callers must retain the same request identity across ambiguous failures and prevent local reuse after gameplay begins.

The account worker now orchestrates a two-stage launch: prepare verified content, then issue an immutable attempt, allowing due credential refresh between stages.

One operation/lease is admitted at a time.

Explicit retry after an ambiguous issue failure retains the same UUID, configuration and lease in memory; cancel/logout discard unpublished resources on the worker.

A successful receipt produces a single-use OnlineLaunch bound to the player and selected revision. It can be taken within 60 seconds while signed in, and must be returned to the worker after stopping resource consumers, even after logout.

A taken lease cannot be revoked by deleting its files under gameplay.

The app retains the original owner, uses server-issued settings, redirects retries to the online catalog, and excludes online runs from local results.

Online completion moves the completed live trace to the account worker exactly once, without copying its event vector or mixing local scores.

The worker persists against the original taken lease owner even after logout, and the result screen distinguishes saving, saved/pending and server accepted (not verified).

The portable replay outbox store is implemented separately: one immutable LOCOUT01 envelope per request UUID, original LOCREP04 bytes and SHA-256, issued receipt and chart offset, owner and trusted API origin scope. It atomically creates complete records without overwriting conflicts, validates bounded metadata and replay identity on reopen, and removes only against a matching queued/running/verified server receipt. Limits are 64 pending records / 256 MiB per owner and 256 scanned directory entries; corrupt records fail closed, no automatic deletion or migration.

This is a private local queue, not proof of score authenticity.

A bounded binary PUT now checks length and SHA-256 with Windows CNG, sends the immutable replay buffer in 64 KiB chunks, and reuses the TLS/redirect/cancellation policy.

Submission reconciles the owner-scoped attempt via authenticated GET before uploading; an already queued/running/verified receipt removes the record without retransmission, uploading waits, conflicts and terminal failures retain it.

The Windows account backend implements save/list/submit adapters. Account-worker scheduling and completion capture are implemented.

One in-memory save job is retained until written, with five-second retry and new launches blocked while unsaved. Normal shutdown attempts to drain local persistence before joining; a crash before persistence or a permanently unavailable disk can still lose that in-memory trace.

The worker scans the signed-in owner's disk queue on login, serves one record at a time round-robin, pauses between requests (1 second after acceptance, 15 seconds after other results, 30 seconds when empty or unavailable), and prioritizes due refresh and user map operations. Logout cancels network activity and clears the visible queue; the original owner's files survive.

A pending upload may delay a newly requested map operation by the bounded transfer time.

The live result watcher starts after the outbox has received matching durable acceptance. It binds owner/request UUID, frozen attempt, exact replay SHA-256/length and scorable count.

The account worker polls attempt status (3 seconds pending, 15 seconds after transient errors), fetches the score only when verified, strictly validates all 16 score fields, and stops on terminal status, logout or lease return.

Native Results displays server grades, accuracy, PP, combo, timing statistics and histogram, separately labels rank approval, and never persists these as local scores.

The watcher is deliberately scoped to the open result; historical browsing uses the separate ONLINE / SCORES API and UI.

The online catalog includes a QUEUE tab with bounded immutable per-record snapshots (request UUID, last observed submission status, terminal state).

Manual refresh/retry/discard commands are owner- and generation-bound and run on the account worker. Discard requires explicit confirmation, deletes only the selected canonical regular local record, including corrupt payloads, and never mutates server scores or attempts. Oversize records remain visible while byte accounting saturates at the storage limit. Terminal/conflict entries are skipped during automatic retries within a login; manual retry reconciles the original identity. Statuses are session-local and refreshed after login.

Invalid paths or excessive directory entries fail closed; operator repair may be necessary.

An unsaved in-memory trace is not a disk queue entry and cannot yet be discarded through this UI.

Server upload admission now freezes the first digest and size across up to three upload runs. Failed body transfers return to retryable while unexpired; retries recheck active owner, map visibility, rule versions, slots and quotas, without double-counting the retained replay reference. Retryable attempts cannot authorize gameplay. Expiry may carry a frozen replay reference.

The client reconciles and retransmits only the matching immutable bytes.

An API crash can still leave uploading until all API writers are stopped and an operator reconciles the reservation; exhausted and verifier-terminal failures are not reopened.

No automatic retry occurs in the transport.

Before issuing an attempt the account worker atomically persists `outbox/<owner>/attempt.json` in the API-origin-specific store. The versioned journal binds the exact UUID, revision, gameplay digest, duration, rate and mods. An exclusive file lease protects the journal across processes and live play. Explicit retry reuses the same request; a new request first reconciles the previous journal. On restart or return to an account, recovery prefers a valid durable replay over cancellation. A corrupt replay or journal is retained and reported, never silently replaced. Otherwise recovery sends the same issuance settings to `PUT /api/v1/attempts/{requestId}/abandon`: 200 confirms abandonment of an issued unused attempt, 204 records an opaque pre-issuance tombstone, and 409 triggers receipt reconciliation without deleting accepted replay data. Late issuance of a tombstoned UUID conflicts. Unused abandoned/expired/revoked attempts release admission capacity; daily admission caps apply. Terminal receipts remain retained for idempotency; storage retention is W11. QUEUE reports recovery status. A crash before replay persistence can still lose an unsaved trace.

The native online catalog now offers fixed 50–150% rates and all non-assisted modifiers via the shared PlayMods registry, conflict rules and rate helpers.

The draft is separate from offline play settings, retained across catalog reentry for the same owner, and reset on observed owner change.

During preparation/issuance/retry the controls show the frozen request and cannot mutate it. Catalog stars remain NM values; Random seed comes only from the server.

Each new play obtains a new attempt, while an ambiguous issuance retry reuses the same configuration and UUID.

The server transfer budget is process-local;
distributed admission, moderation and revocable delivery remain production gates.

Public publication lifecycle (planned): draft/private, pending review,
unranked, ranked/loved (policy to be defined), archived/disabled. Publication and
ranking eligibility are separate decisions. Only authorized owners or
moderators may update status. Public downloads should use controlled
object URLs/CDN delivery with revocation support. Implement uploader
permissions, reports, takedowns, appeals and repeat-infringer handling
before accepting public uploads; see the [hosting policy](https://github.com/vaphe1ka/LOCUS#community-chart-packs-with-music--future-hosting-policy).
In-game reports, holds, appeals and private privacy receipts/retirement are implemented; approved legal/support operations, contacts and retention policy on the actual host are still required.

For native publication, the shared Windows HTTPS transport supports a
file-backed binary PUT up to the 320 MiB archive limit. It opens a regular
non-reparse file with read-only sharing, checks its exact size and SHA-256
before transmission, rewinds the same handle, and sends 64 KiB chunks
through the existing authenticated TLS request path. Replay buffer limits
are unchanged. Publication receipt parsing binds the request UUID, archive
digest/length, job identity, state, verification runs, upload runs and publication
identity. The account worker reconciles GET before PUT and never overwrites
an ambiguous reservation. SET exports only a saved managed set on a background
worker. A pending archive is committed before the first network request and
reopened on sign-in, even after restart. Status is owner scoped; PAUSE stores
a durable local marker before cancelling the transport, RESUME reconciles the
same UUID, and a terminal receipt retires the disk record. Pausing does not
withdraw server work. Schema 11 freezes the digest and permits at most three
HTTP upload runs; failed body transfers close the previous writer before any
new reservation. Actual API-process crashes still require operator reconciliation.
The UI exposes transfer/validation states, not per-byte progress. HTTP ingress
remains opt-in on the private loopback stand.

Owner-scoped current publication reads are implemented at
`GET /api/v1/me/sets` and `GET /api/v1/me/sets/{id}`: keyset list by
stable authoring ID, server set/package IDs, and a single-snapshot detail
with all current difficulty/revision and authoring IDs. Active player
authorization and no-store apply independently of upload opt-in. No
historical or synthetic rows; foreign set detail is 404. Native SET uses
the exact authoring-ID filter on the account worker, displays current
server set/publication short IDs or no current publication, and rejects
late identity results after selection/account changes. The full identity
remains in the owner-scoped view. Refresh is bounded and does not perform
network I/O on the UI thread. Portable publication outbox storage now exists with one pending archive per
origin/owner, version-1 JSON request/base identity, exact digest/size checks,
atomic staging and retirement, an exclusive per-owner disk lock and a persistent
pause marker. The editor uses this store; local state survives logout and restart.
Schema 12 requires explicit create (base=none) or update (server set and
expected base publication UUID). The job freezes that identity before upload;
commit serializes on owner/authoring set identity, checks current pointers,
rejects wrong-owner/stale base with base_conflict, and atomically commits the
success receipt with publication pointers. Exact UUID retries return their
original receipt. Legacy HTTP reservations cannot make blind updates.
Schema 13 maps each immutable package revision to a competition root
revision constrained to the same stable difficulty, gameplay/audio digests,
difficulty version and decoded duration. Migration assigns each existing
revision its own root: no retrospective score merge. New publications reuse
only the previous active equivalent competition; gameplay changes or
reintroduced removed difficulties start unranked competitions. Package
revision IDs remain replay inputs. Rank moderation applies to competition
members; a ranked active competition that changes or disappears invalidates
global PP in the same transaction.
Schema 14 allows explicit current-base updates with historical archive bytes
as new publications, preserving immutable historical revisions. Only an
unchanged current package or an exact request retry reuses its receipt.
Schema 15 owner set withdrawal/restore is a versioned, base-checked
transaction under the same advisory lock as publication and ranking.
Every previously public package revision becomes withdrawn, with current
membership recorded; restore reopens only those rows, unranked. Existing
attempts and admitted publication updates freeze the set visibility epoch
and cannot commit after withdrawal/restoration. Audit records actor, base,
state transition and reason. Held sets cannot be restored by owners.
The native SET panel confirms online withdrawal/restoration separately
from local trash operations. Schema 16 withdraws omitted difficulties and
their historical public revisions atomically with a full replacement snapshot;
the editor confirms this before packaging. Mixed historical archives containing
withdrawn charts are not deliverable. Reintroducing a chart creates a new,
unranked competition. Existing verified scores and replay inputs remain stored.

## 7. Foundation status and active roadmap

W0–W6 are historical foundation milestones. They describe implemented private
components and incomplete acceptance, not an additional active task list.

| Foundation | Status |
| --- | --- |
| W0–W2: portable rules, package validation, local identity/replay/PP | Implemented; human calibration pending |
| W3: private identity, API, database, isolated workers | Implemented for private stand |
| W4: private vertical slice | Implemented; one Windows/WSL end-to-end play confirmed |
| W5: native catalog and publication | Implemented; broader manual acceptance pending |
| W6: private rankings, profiles and operator rank moderation | Implemented at private scale; public readiness not achieved |

The single active product checklist is [ROADMAP.md](https://github.com/vaphe1ka/LOCUS/blob/main/docs/ROADMAP.md), W7 onward.
It absorbs all remaining acceptance, lifecycle, moderation, ranking, storage,
security and production tasks. Use [private stand acceptance](../infra/dev/README.md)
and [Windows acceptance](https://github.com/vaphe1ka/LOCUS/blob/main/docs/WINDOWS_ACCEPTANCE.md) as test procedures, not competing
plans. Historical implementation ordering is available in Git history.

## 8. Target policy and current implementation boundary

The following are design decisions for W7–W12, not claims about current behavior:

- Separate stable server set/difficulty identity, immutable publication/package
  identity and competition revision identity. Metadata-only changes preserve
  comparable results; gameplay changes create an unranked competition revision.
- Separate visibility, moderation hold, map competition status, score verification,
  score visibility and global PP eligibility. Visible Unranked/Loved maps have
  leaderboards but do not grant global PP. Only active eligible Ranked revisions
  contribute; historical scores remain available subject to visibility/retention.
- Owner withdrawal is reversible only when policy permits; it cannot bypass a
  moderation/legal hold. No immediate physical deletion of referenced objects.
- Offline runs never implicitly enter global ranking. Versioned eligibility and
  human calibration must precede public competition.
- Keep the existing modular server and native-first client; public hosting,
  account lifecycle, legal/privacy workflow and capacity acceptance are W11–W12.
  A future web frontend consumes the same API. Real-time channels are deferred
  until presence/chat/multiplayer requires them.

Implementation must update the applicable schema, protocol, and documentation
when each policy becomes effective. Until then the behavior described in the
current private contracts and section 9 applies.

## 9. Native private playtest and ranking views

The [private playtest harness](../infra/dev/README.md) combines existing HTTPS identity, PostgreSQL, object storage and isolated worker components with a separate queue supervisor and generated PCM test map. The supervisor alternates the existing job paths with per-job budgets, fails closed on unsafe infrastructure and reconciles interrupted claims only after proving exclusive scheduler/workspace ownership. The Windows launcher sets only loopback origins. The first physical Windows/WSL playtest verified sign-in, download, HD gameplay and server-scored replay submission (10.7 PP). Broader manual acceptance, general decoder parity and public deployment remain unverified; same-UID private development is not a security boundary. No public hosting is enabled.

The ONLINE MAPS selection exposes LEADERBOARD for the chosen immutable revision. The account worker reads the public board without sending a bearer, checks each bounded page (revision, policy/PP version, unique players/attempts, rank, category and ordering) and publishes an owner-scoped immutable snapshot. Package revisions resolve to their competition, so equivalent
metadata-only updates share the same approved score board. Unranked maps
have non-global-PP boards; verified but unapproved scores remain in
private history. The presenter renders rank, player, PP, accuracy, combo and mods, with manual refresh/cancel. Global ranking and profile links are implemented below; public replay retrieval remains unavailable.

Public `/api/v1/players/{id}/profile` returns active player identity and join date, count of active ranked competitions with a Performance V4 approved score,
and top ten best results (one per competition, PP/accuracy/attempt ID order,
with exact package revision on the score). The existing identity route is unchanged. The query reads only approved ranked scores in a single statement snapshot; no private attempts, replay paths or credentials are exposed. Global Ranking V1 PP and position come from the same statement snapshot; unranked players have zero PP and a null position. Native ONLINE PROFILE opens the current player's public profile, and selecting a player from a leaderboard opens theirs with a return-to-board action. The account worker binds the bounded public response to the selected UUID and discards late results on cancellation/logout. Ranking V1 below supplies the aggregate projection.

Global Ranking V1 uses a rebuildable indexed PostgreSQL projection table
(schema 24) with one best positive rank-approved Performance V4 score per
stable difficulty in its active ranked competition only. The top 100 weighted contributions decay by 0.95; total rounded to six decimals, ties ordered by UUID. Bounded read endpoint returns snapshot and refresh timestamp. Explicit operator command rebuilds atomically under the ranking lock, commits timestamp and preserves the previous snapshot on failure. Active players checked live. Supported private moderation commands now refresh atomically; out-of-band edits require explicit refresh. Public deployment is not supported. Native ONLINE / RANKING displays the top 50 with total PP, ranked difficulty count and snapshot UTC timestamp. Clicking a player opens the public profile; return restores the ranking snapshot. Reads use the existing account worker and public HTTPS endpoint without bearer; leaving cancels pending work.

Private rank moderation now has operator CLI commands for rank/unrank and approve/revoke. Only deliverable current-rule revisions and real server-issued verified scores with active owners qualify. Mutations serialize on a ranking advisory lock and refresh the global snapshot in the same transaction, so failure rolls back both. The explicitly opted-in trusted local scheduler can approve newly verified eligible scores at persistence time; default verification still stores unapproved results. No public write routes, audit trail or anomaly detection yet. Normal mutations now update affected players only; the canonical view is shared by profile and full rebuild. Map invalidation selects affected owners inside PostgreSQL.

Current set detail includes `authoringDifficultyId` on each difficulty. Clients
match an installed snapshot by origin, set, publication and authored difficulty
ID, never by title or list order. A changed publication requires explicit update.

Downloaded PLAY menu media uses one debounced asynchronous reader keyed by immutable
publication, not extracted paths. It verifies the archive, reads encoded audio,
decodes artwork and releases the temporary extraction on the worker. Only bytes
and CPU pixels reach the window/audio owner. Inventory V3 adds previewStartMs;
older derived indexes rebuild automatically.

Schema 23 introduces `verified_scores.board_approved`, with rank approval implying
board approval. Existing approvals are migrated conservatively; unapproved rows
remain private. Trusted private auto-approval publishes eligible verified unranked
scores without global PP. `ranking score UUID publish` grants board-only approval;
`revoke` clears both approvals. Map boards accept visible unranked competitions,
return policyVersion=1, ranked and per-row rankApproved, and use the same stable
PP/accuracy/attempt comparator; native labels distinguish map points from PP.
Global ranking eligibility and weighting are unchanged. Public moderation policy
remains W10.

Board pagination returns `firstRank`, `ownRank` (optional requested public player ID)
and `next` (last best attempt UUID when another page exists). Filters are exact
rate and/or modifier mask, applied before best-per-player selection. Each response
uses one repeatable-read snapshot; stale/non-best cursors return an empty page.
Native board can refresh, select all or current mods, advance and see own rank.

Schema 24 replaces the materialized global ranking view with an indexed projection
using the canonical `ranked_best_v1` and `global_ranking_computed_v1` views.
Ranked best-play identity, positive PP, top 100 and 0.95 decay remain unchanged;
profile count/top use that same eligibility. Score writes update one player;
competition/set changes update affected players only. Mutation, projection and
snapshot stamp commit together under the existing advisory lock. Operator
`refresh-ranking` is a full MVCC-safe rebuild; no routine full rebuild is needed.

Public profile history is a separate current-formula mode of the profile endpoint,
with ten attempts per page, stable PP/accuracy/attempt order, and cursor scoped
to the same active player and visible board-approved scores. Repeated attempts
are retained; revoked, private, hidden and old-rule scores are excluded. The
native account worker binds page requests to the current profile snapshot.

Public score/replay delivery uses `/api/v1/scores/{attemptId}` and `/replay`,
behind the active-player policy and private delivery switch. Both use the same
verified/board-approved, active owner, visible deliverable revision and current
rule eligibility. The immutable descriptor binds attempt/player/revision,
gameplay digest, duration, rules, mods/seed, grade counts and replay length/hash.
Replay streaming shares the archive admission slots, verifies the entire stored
object before sending bytes, and rechecks the descriptor and requesting player.
No request UUID, storage key or private filesystem path is exposed. Range is
unsupported; in-flight bytes already delivered cannot be revoked retroactively.

The portable public-score contract has a distinct spectator-only descriptor.
Client verification binds the exact map gameplay hash, duration, rule versions,
replay hash, mod settings and authoritative chart offset; rejudging must match
all grades and combo. Server PP stays presentation data. A public descriptor
never becomes an issued attempt or a replay outbox record.

Spectator preparation uses the existing authenticated revision transport,
immutable archive installer and bounded binary download. A separate disposable
stage holds the replay only while verification runs. The worker reauthorizes
the score after rejudging; the spectator payload contains no issuance receipt.

Native WATCH is available on visible board/profile rows. The account manager
validates the selected snapshot, prepares the immutable revision and replay,
and hands the owner thread a spectator-only launch lease. The same asynchronous
media preparation is used for play and replay. No issuance receipt exists for
spectators; both the capture API and session completion reject them. The viewer
uses GameSession replay controls and original server score presentation.
