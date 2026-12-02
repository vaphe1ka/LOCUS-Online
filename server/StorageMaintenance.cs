using System.Globalization;
using Npgsql;

namespace Locus.Server;

// All destructive operations validate the bounded layout and hold exclusive
// root ownership. Committed content additionally requires a fresh DB reference scan.
internal static class StorageMaintenance
{
    private const int MaxEntries = 1_000_000;
    private const int BatchSize = 256;
    private static readonly TimeSpan Grace = TimeSpan.FromHours(1);

    internal sealed record Inventory(bool Busy, long Objects, long ObjectBytes,
        long Pending, long PendingBytes, long ReclaimablePending, long ReclaimablePendingBytes,
        long Removed, long RemovedBytes, long CapacityBytes, long FreeBytes,
        long Quarantined, long QuarantinedBytes);

    private static bool Hex(string value, int length) =>
        value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static Inventory Inspect(FileBlobStore store, bool apply, CancellationToken ct)
    {
        using var lease = store.TryLockIngress(exclusive: true);
        if (lease is null) return new(true, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        return Scan(store, apply, ct);
    }

    private static Inventory Scan(FileBlobStore store, bool apply, CancellationToken ct,
        Action<string,long>? visitObject = null,
        Action<string,string,long,long>? visitQuarantine = null)
    {
        var cutoff = DateTime.UtcNow - Grace;
        long objects = 0, objectBytes = 0, pending = 0, pendingBytes = 0;
        long quarantined = 0, quarantinedBytes = 0;
        long reclaimable = 0, reclaimableBytes = 0, removed = 0, removedBytes = 0;
        var batch = new List<(string Path, long Bytes)>(BatchSize);
        var shards = 0;
        foreach (var shard in Directory.EnumerateFileSystemEntries(store.Root))
        {
            ct.ThrowIfCancellationRequested();
            var prefix = Path.GetFileName(shard);
            if (prefix == FileBlobStore.AllocationDirectory)
            {
                LinuxPrivateFiles.RequirePrivateDirectory(shard);
                if (Directory.EnumerateFileSystemEntries(shard).Any())
                    throw new IOException("Unexpected allocation gate content.");
                continue;
            }
            if (++shards > 256 || !Hex(prefix, 2))
                throw new IOException("Invalid object shard layout.");
            LinuxPrivateFiles.RequirePrivateDirectory(shard);
            foreach (var path in Directory.EnumerateFileSystemEntries(shard))
            {
                ct.ThrowIfCancellationRequested();
                if (objects + pending + quarantined >= MaxEntries)
                    throw new IOException("Object inventory entry budget exceeded.");
                var name = Path.GetFileName(path);
                if (name.StartsWith(".pending-", StringComparison.Ordinal) && Hex(name[9..], 32))
                {
                    var bytes = LinuxPrivateFiles.RequireScratchFile(path, BlobReference.MaxBytes);
                    pending++;
                    pendingBytes += bytes;
                    if (File.GetLastWriteTimeUtc(path) <= cutoff)
                    {
                        reclaimable++;
                        reclaimableBytes += bytes;
                        if (apply && batch.Count < BatchSize) batch.Add((path, bytes));
                    }
                }
                else if (TryQuarantineName(name, prefix, out var digest, out var marked))
                {
                    var bytes = LinuxPrivateFiles.RegularSize(path, BlobReference.MaxBytes, stored: true);
                    quarantined++;
                    quarantinedBytes += bytes;
                    visitQuarantine?.Invoke(path, digest, bytes, marked);
                }
                else
                {
                    if (!Hex(name, 64) || !name.StartsWith(prefix, StringComparison.Ordinal))
                        throw new IOException("Unexpected object store entry.");
                    var bytes = LinuxPrivateFiles.RegularSize(path, BlobReference.MaxBytes, stored: true);
                    objectBytes += bytes;
                    objects++;
                    visitObject?.Invoke(name, bytes);
                }
            }
        }
        // Every entry is validated before any file is deleted. Writers
        // remain excluded for the entire scan and bounded mutation.
        ct.ThrowIfCancellationRequested();
        var changed = new HashSet<string>();
        foreach (var item in batch)
        {
            File.Delete(item.Path);
            removed++;
            removedBytes += item.Bytes;
            changed.Add(Path.GetDirectoryName(item.Path)!);
        }
        foreach (var shard in changed) LinuxPrivateFiles.SyncDirectory(shard);
        var volume = new DriveInfo(store.Root);
        return new(false, objects, objectBytes, pending, pendingBytes,
            reclaimable, reclaimableBytes, removed, removedBytes, volume.TotalSize, volume.AvailableFreeSpace,
            quarantined, quarantinedBytes);
    }

    internal sealed record Audit(bool Busy, Inventory? Inventory, int ReferenceDigests,
        long ReferencedObjects, long ReferencedBytes, long UnreferencedObjects, long UnreferencedBytes,
        int MissingRequired, int MissingOptional, int SizeMismatches, int ConflictingDigests,
        IReadOnlyList<string> MissingRequiredSample, IReadOnlyList<string> UnreferencedSample);

    private sealed record ContentReference(long? Minimum, long? Maximum, bool Required)
    {
        internal bool Matches(long bytes) => Minimum is null || (bytes == Minimum && bytes == Maximum);
    }

    // All historical publications and retained attempts/jobs protect their
    // existing bytes, even if withdrawn, suspended or terminal. Call only
    // under exclusive root ownership; new references cannot race this scan.
    private static async Task<Dictionary<string,ContentReference>> ReadReferencesAsync(
        NpgsqlDataSource db, CancellationToken ct)
    {
        var refs = new Dictionary<string,ContentReference>(StringComparer.Ordinal);
        await using (var connection = await db.OpenConnectionAsync(ct))
        await using (var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct))
        {
            await using var query = new NpgsqlCommand("""
                WITH refs AS (
                    SELECT archive_sha256 AS digest,archive_bytes AS bytes,true AS required FROM map_publications
                    UNION ALL SELECT sha256,bytes,true FROM map_publication_files
                    UNION ALL SELECT thumbnail_sha256,@thumbnailBytes,true FROM map_publications
                        WHERE thumbnail_sha256 IS NOT NULL
                    UNION ALL SELECT archive_sha256,archive_bytes,state IN ('queued','running','succeeded')
                        FROM publication_jobs WHERE raw_released_at IS NULL
                    UNION ALL SELECT replay_sha256,replay_bytes,state IN ('queued','running','verified')
                        FROM attempts WHERE replay_sha256 IS NOT NULL AND
                            (raw_released_at IS NULL OR EXISTS(
                                SELECT 1 FROM verified_scores v WHERE v.attempt_id=attempts.id))
                )
                SELECT digest,min(bytes),max(bytes),bool_or(required) FROM refs GROUP BY digest
                """, connection, tx);
            query.Parameters.AddWithValue("thumbnailBytes", (long)WorkerMedia.ThumbnailBytes);
            await using (var rows = await query.ExecuteReaderAsync(ct))
                while (await rows.ReadAsync(ct))
                {
                    if (refs.Count == MaxEntries) throw new IOException("Reference inventory budget exceeded.");
                    var digest = rows.GetString(0);
                    long? minimum = rows.IsDBNull(1) ? null : rows.GetInt64(1);
                    long? maximum = rows.IsDBNull(2) ? null : rows.GetInt64(2);
                    if (!Hex(digest,64) || minimum is < 1 || maximum is > BlobReference.MaxBytes)
                        throw new IOException("Invalid retained content identity.");
                    var required = rows.GetBoolean(3);
                    if (required && minimum is null) throw new IOException("Required content length missing.");
                    refs.Add(digest, new(minimum, maximum, required));
                }
            await tx.CommitAsync(ct);
        }
        return refs;
    }

    internal static async Task<Audit> AuditAsync(FileBlobStore store, NpgsqlDataSource db, CancellationToken ct)
    {
        using var lease = store.TryLockIngress(exclusive: true);
        if (lease is null) return new(true,null,0,0,0,0,0,0,0,0,0,[],[]);
        var refs = await ReadReferencesAsync(db, ct);
        var conflicts = refs.Values.Count(r => r.Minimum != r.Maximum);
        var referenceCount = refs.Count;
        long referenced = 0, referencedBytes = 0, unreferenced = 0, unreferencedBytes = 0;
        var mismatches = 0;
        var unreferencedSample = new List<string>(32);
        var inventory = Scan(store, false, ct, (digest,bytes) =>
        {
            if (refs.Remove(digest, out var reference))
            {
                referenced++;
                referencedBytes += bytes;
                // Legacy attempts retained a digest but no byte length. They
                // still protect existing bytes; only known lengths can disagree.
                if (!reference.Matches(bytes)) mismatches++;
            }
            else
            {
                unreferenced++;
                unreferencedBytes += bytes;
                if (unreferencedSample.Count < 32) unreferencedSample.Add(digest);
            }
        });
        var missing = refs.Count(entry => entry.Value.Required);
        return new(false, inventory, referenceCount, referenced, referencedBytes, unreferenced, unreferencedBytes,
            missing, refs.Count-missing, mismatches, conflicts,
            refs.Where(entry => entry.Value.Required).Take(32).Select(entry => entry.Key).ToArray(),
            unreferencedSample.AsReadOnly());
    }

    private const string QuarantinePrefix = ".quarantine-";
    private static readonly TimeSpan OrphanGrace = TimeSpan.FromDays(1);
    private static readonly TimeSpan QuarantineGrace = TimeSpan.FromDays(7);

    private static bool TryQuarantineName(string name, string shard, out string digest, out long marked)
    {
        digest = "";
        marked = 0;
        if (!name.StartsWith(QuarantinePrefix, StringComparison.Ordinal)) return false;
        // Name contains the exact digest and the UTC ticks of the atomic move,
        // not the object's potentially much older modification timestamp.
        var body = name[QuarantinePrefix.Length..];
        if (body.Length != 84 || body[64] != '-' || !Hex(body[..64], 64) ||
            !body.StartsWith(shard, StringComparison.Ordinal) ||
            !long.TryParse(body.AsSpan(65), NumberStyles.None, CultureInfo.InvariantCulture, out marked) ||
            marked <= 0 || marked > DateTime.MaxValue.Ticks)
            throw new IOException("Invalid quarantine identity.");
        digest = body[..64];
        return true;
    }

    internal sealed record OrphanResult(bool Busy, bool Blocked, bool Apply, string Phase,
        long Eligible, long EligibleBytes, long Changed, long ChangedBytes,
        int MissingRequired, int SizeMismatches, int ConflictingDigests, long ProtectedQuarantine,
        IReadOnlyList<string> Sample);

    // Explicit operator command. Never delete referenced content, including
    // optional/legacy references; repeat SQL + filesystem validation before
    // each batch. No destructive operation follows a stale exported manifest.
    internal static async Task<OrphanResult> CollectOrphansAsync(FileBlobStore store,
        NpgsqlDataSource db, bool sweep, bool apply, CancellationToken ct)
    {
        var phase = sweep ? "sweep" : "quarantine";
        using var lease = store.TryLockIngress(exclusive: true);
        if (lease is null) return new(true,false,apply,phase,0,0,0,0,0,0,0,0,[]);
        var refs = await ReadReferencesAsync(db, ct);
        var missing = refs.Where(x => x.Value.Required).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        var conflicts = refs.Values.Count(r => r.Minimum != r.Maximum);
        var now = DateTime.UtcNow;
        long eligible = 0, eligibleBytes = 0, protectedQuarantine = 0;
        var mismatches = 0;
        var batch = new List<(string Path,string Digest,long Bytes)>(BatchSize);
        void Candidate(string path, string digest, long bytes)
        {
            eligible++;
            eligibleBytes += bytes;
            if (batch.Count < BatchSize) batch.Add((path,digest,bytes));
        }
        Scan(store, false, ct, (digest,bytes) =>
        {
            if (refs.TryGetValue(digest, out var reference))
            {
                missing.Remove(digest);
                if (!reference.Matches(bytes)) mismatches++;
                return;
            }
            if (sweep) return;
            var path = Path.Combine(store.Root, digest[..2], digest);
            if (File.GetLastWriteTimeUtc(path) <= now - OrphanGrace)
                Candidate(path,digest,bytes);
        }, (path,digest,bytes,marked) =>
        {
            if (refs.ContainsKey(digest))
            {
                protectedQuarantine++;
                return;
            }
            if (sweep && marked <= (now - QuarantineGrace).Ticks)
                Candidate(path,digest,bytes);
        });
        var blocked = missing.Count != 0 || mismatches != 0 || conflicts != 0;
        long changed = 0, changedBytes = 0;
        if (apply && !blocked)
        {
            foreach (var item in batch)
            {
                ct.ThrowIfCancellationRequested();
                var shard = Path.GetDirectoryName(item.Path)!;
                if (sweep) File.Delete(item.Path);
                else
                {
                    var target = Path.Combine(shard, QuarantinePrefix + item.Digest + "-" +
                        now.Ticks.ToString("D19", CultureInfo.InvariantCulture));
                    if (!LinuxPrivateFiles.Publish(item.Path,target))
                        throw new IOException("Quarantine destination already exists.");
                }
                LinuxPrivateFiles.SyncDirectory(shard);
                changed++;
                changedBytes += item.Bytes;
            }
        }
        return new(false,blocked,apply,phase,eligible,eligibleBytes,changed,changedBytes,
            missing.Count,mismatches,conflicts,protectedQuarantine,
            batch.Take(32).Select(x => x.Digest).ToArray());
    }

    // Restore is explicit and verifies the actual content before moving it.
    // Never replace an active object or choose between ambiguous copies.
    internal static async Task<BlobReference> RestoreOrphanAsync(FileBlobStore store,
        string digest, CancellationToken ct)
    {
        if (!Hex(digest,64)) throw new ArgumentException("Invalid quarantine digest.");
        using var lease = store.TryLockIngress(exclusive: true) ??
            throw new IOException("Object store busy.");
        string? found = null;
        long size = 0;
        Scan(store,false,ct,visitQuarantine:(path,key,bytes,_) =>
        {
            if (key != digest) return;
            if (found is not null) throw new IOException("Multiple quarantine copies.");
            found = path;
            size = bytes;
        });
        if (found is null) throw new IOException("Quarantine object missing.");
        var expected = new WorkerContract.Digest(size,digest);
        var reference = BlobReference.FromDigest(expected);
        await using (var verified = await FileBlobStore.OpenVerifiedPathAsync(found,reference,ct)) { }
        ct.ThrowIfCancellationRequested();
        var shard = Path.GetDirectoryName(found)!;
        if (!LinuxPrivateFiles.Publish(found,Path.Combine(shard,digest)))
            throw new IOException("Active object already exists.");
        LinuxPrivateFiles.SyncDirectory(shard);
        return reference;
    }

    internal sealed record ScrubPage(bool Busy, string Shard, string? Next,
        int Checked, long CheckedBytes, IReadOnlyList<string> Failed);

    // One shard, bounded selection and bounded hashing. The shared writer
    // lease permits ordinary puts but excludes exclusive maintenance. New
    // objects below a cursor may appear between pages; repeat periodically.
    internal static async Task<ScrubPage> ScrubAsync(FileBlobStore store, string prefix,
        string? after, CancellationToken ct)
    {
        if (!Hex(prefix, 2) || (after is not null &&
            (!Hex(after, 64) || !after.StartsWith(prefix, StringComparison.Ordinal))))
            throw new ArgumentException("Invalid scrub shard or cursor.");
        using var lease = store.TryLockIngress(exclusive: false);
        if (lease is null) return new(true, prefix, after, 0, 0, []);
        const int pageSize = 64;
        const long byteBudget = 512L * 1024 * 1024;
        var shard = Path.Combine(store.Root, prefix);
        if (!Directory.Exists(shard))
        {
            // A missing shard is normal; a dangling link or non-directory
            // is not. Enumerate the parent instead of following the entry.
            if (Directory.EnumerateFileSystemEntries(store.Root, prefix).Any())
                throw new IOException("Invalid object shard.");
            return new(false, prefix, null, 0, 0, []);
        }
        LinuxPrivateFiles.RequirePrivateDirectory(shard);
        var candidates = new SortedSet<string>(StringComparer.Ordinal);
        var entries = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(shard))
        {
            ct.ThrowIfCancellationRequested();
            if (++entries > MaxEntries) throw new IOException("Scrub entry budget exceeded.");
            var name = Path.GetFileName(path);
            // Writers may create/remove a pending name during this scan.
            if (name.StartsWith(".pending-", StringComparison.Ordinal) && Hex(name[9..], 32))
                continue;
            if (TryQuarantineName(name,prefix,out _,out _)) continue;
            if (!Hex(name, 64) || !name.StartsWith(prefix, StringComparison.Ordinal))
                throw new IOException("Unexpected object store entry.");
            if (after is not null && string.CompareOrdinal(name, after) <= 0) continue;
            candidates.Add(name);
            if (candidates.Count > pageSize + 1) candidates.Remove(candidates.Max!);
        }
        var failed = new List<string>();
        var checkedCount = 0;
        long checkedBytes = 0;
        string? last = null;
        foreach (var digest in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (checkedCount == pageSize)
                return new(false, prefix, last, checkedCount, checkedBytes, failed.AsReadOnly());
            try
            {
                var size = LinuxPrivateFiles.RegularSize(Path.Combine(shard, digest),
                    BlobReference.MaxBytes, stored: true);
                if (size > byteBudget - checkedBytes)
                    return new(false, prefix, last, checkedCount, checkedBytes, failed.AsReadOnly());
                checkedBytes += size;
                await using var verified = await store.OpenVerifiedAsync(new WorkerContract.Digest(size, digest), ct);
            }
            catch (IOException) { failed.Add(digest); }
            catch (UnauthorizedAccessException) { failed.Add(digest); }
            checkedCount++;
            last = digest;
        }
        return new(false, prefix, null, checkedCount, checkedBytes, failed.AsReadOnly());
    }
}
