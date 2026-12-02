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
Committed-object GC still requires a reference-aware, race-safe lifecycle
protocol. Pending names can be cleaned using the bounded exclusive maintenance
command below. Production requires aggregate capacity/admission quotas,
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
Put checks available space including a 64 MiB reserve and requests file
preallocation; provision a dedicated hard-capacity filesystem for actual
aggregate disk limits. The free-space check alone is not a concurrent quota.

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
