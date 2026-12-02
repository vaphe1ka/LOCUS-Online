# Private content-addressed object storage

The initial single-host backend implements IBlobStore on a dedicated,
durable local Linux filesystem. S3-compatible storage remains the intended
multi-host backend behind the same content-identity contract; no S3 service
is required to exercise the first private publication transaction.

Logical key: sha256/<64 lowercase hex>. Physical layout: root/HH/HASH,
where HH is the first two hex digits. Object references carry key, exact
byte length and SHA-256. Filenames, owner and original extension are
metadata, not part of object identity. No user-controlled relative path
enters the store. Maximum blob size is 320 MiB.

The operator provisions a private mode-0700 root owned by the non-root
service UID and trusted ancestors. Never mount it into any worker, serve
it as a static web root, or allow concurrent untrusted writers. Shards
are mode 0700; committed objects are mode 0400. These are application
immutability guarantees, not protection against root or a compromised
storage owner. The directory tree must not be mutable by other users.

A put streams and hashes the source, enforces exact size, flushes data
and mode to disk, uses renameat2(RENAME_NOREPLACE) in the same directory,
and fsyncs directories. Concurrent identical puts converge to one file;
a corrupt existing object fails closed, never gets replaced. Reads verify
length and digest on the opened stream before exposing it. No silent
fallback to weaker rename semantics. Use a filesystem with verified
durability guarantees; provision root durably before use.

The original uncompressed .locuspack and individual assets are both
stored: exact archive download and cross-revision asset deduplication
have different roles. This costs extra storage in the private slice.
A storedPackage receipt is not a publication. The private publish-map
command commits PostgreSQL package inventories and revisions only after
all required object puts return successfully. The private publication queue also retains raw input references before
validation, including terminal jobs. Future GC must account for these
references. Private HTTP ingestion reserves quota and a durable input
reference before streaming into the store; it is disabled by default.
Server-issued attempts also retain replay references across upload, queue and
terminal states; they use the same ingress slots and their own retained-byte
budgets. Future GC must include both publication jobs and attempts.
An interrupted job can leave unreferenced complete objects or pending
files, but must not expose a partial object under a content key.
Committed orphan cleanup is available only through the explicit reference-aware
quarantine and sweep commands below. Pending names have a separate bounded
exclusive maintenance command. Production requires aggregate capacity/admission quotas,
backups, integrity scrubbing, independent read/write credentials,
durable staging, object lifecycle and S3 conditional-create semantics.

Private revision delivery uses the verified read interface to stream an
exact published archive after integrity checking. HTTP never accepts an
object key from a client. Native clients must independently verify size
and SHA-256. Distributed read admission and CDN delivery are pending.

## Capacity and pending-file maintenance

All local object puts hold a shared root-inode writer lock. The private
`object inventory` command takes the exclusive lock, reports logical
committed/pending bytes, filesystem capacity/free bytes and pending files
older than one hour. `object reap-pending --apply` deletes at most 256 of
those pending files after validating the complete bounded inventory. Busy
writers return a busy result; unknown layout, links, nonprivate directories
and invalid files fail closed before mutation. No committed object is deleted.
A separate empty private .allocation directory serializes free-space
admission across all writer processes/shards. Linux fallocate(KEEP_SIZE)
reserves actual blocks before the gate is released; unsupported allocation
or insufficient space fails closed. Streaming does not hold the allocation
gate. The default 64 MiB filesystem reserve can be increased with
LOCUS_OBJECT_RESERVE_BYTES (integer bytes, minimum 64 MiB). Existing immutable
content is verified along with the entire incoming body without allocating
another file. Provision a dedicated capacity-limited filesystem for the
object root and input workspace; the kernel enforces that physical limit.
The gate prevents cooperating allocations racing the reserve, but unrelated
filesystem writers/metadata and other mount users are outside its guarantee.
The empty .allocation inode is part of the private storage layout; do not
remove or replace it while the service runs.

`object reference-audit` additionally reads a repeatable-read PostgreSQL
snapshot of all publication archives/assets/thumbnails, retained publication
jobs and replay attempts (including historical/withdrawn/terminal rows).
It reports referenced/unreferenced counts and bytes, missing required versus
optional objects, size mismatches and conflicting digest lengths, with bounded
samples. It never deletes complete objects or treats a failed upload's missing
object as corruption. Publication and operator admission hold the shared root
lease until their SQL references commit, preventing a concurrent audit from
observing newly committed bytes without their in-flight reference. This is a
size/metadata audit, not a full SHA-256 scrub or a GC deletion manifest.
Legacy replay rows without a recorded length still protect their digest if
present; missing legacy objects are optional and unknown lengths do not
count as size mismatches.

### Content integrity scrub

Run `object scrub HH [AFTER_SHA256]` for a lowercase two-digit hex shard.
The command hashes up to 64 objects and at most 512 MiB of logical content per
page, reusing verified reads. The response includes `checked`, `checkedBytes`
(bytes admitted for verification), `failed` (unreadable or corrupt digest keys),
and `next` (exclusive cursor, null at end). On `busy`, retry the same page.
Sweep shards 00 through ff, passing each non-null next cursor to the same shard.
The shared root lease permits normal writes but excludes exclusive maintenance.
This is a live sweep, not a snapshot: a concurrent insertion behind a cursor
is covered by the next sweep. Unknown shard layout fails closed; pending files
are ignored. A failed digest is a repair/restore signal, not authorization to
replace or delete the object. No database or network connection is needed.

### Explicit orphan quarantine and sweep (private single host)

`object quarantine-orphans` and `object sweep-orphans` are dry runs by
default. Add `--apply` to move/delete at most 256 eligible files per command.
Only canonical objects with no retained SQL reference and a modification time
at least 24 hours old may enter quarantine. The atomic same-shard rename
records a separate UTC quarantine timestamp; only unreferenced quarantined
objects at least seven days old may be swept. Each pass takes exclusive root
ownership, re-reads every historical reference and validates the full layout
before any mutation. Missing required objects, conflicting lengths or size
mismatches block all mutation. A newly referenced quarantine object is never
swept, even if the reference is optional. No history or retained job/replay
row is removed; quota retention policy is separate.

`object restore-orphan SHA256` verifies the quarantined bytes, then restores
the canonical name without replacing an existing object. Ambiguous copies
fail closed. Inventory includes quarantine bytes separately; scrub checks
canonical objects only. Quarantine does not free capacity; sweep reports
logical bytes removed. Use trusted clocks and a private filesystem; do not
run direct SQL or separate operator put/enqueue workflows concurrently with
maintenance. Use `publication-queue enqueue-file PLAYER REQUEST PATH SHA256
BYTES` to protect the full private put-to-reference interval; the stand uses
this command. Ordinary HTTP and worker writes already hold shared ownership.
This layout adds private quarantine names; use only the updated server tools
against a root containing them. No client, HTTP or replay format changes.

Schema 32: `object release-raw [--apply]` separates unsuccessful raw
references from durable receipts. The exclusive root and admission gate
protect bounded retry expiry and seven-day terminal reference release.
Released identities remain in SQL, but cease to pin raw files unless
another retained reference (including any verified score) protects them.
No bytes move; quarantine and sweep retain independent grace periods.
