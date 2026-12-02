namespace Locus.Server;

// Pending files are never referenced by a DB row or content key. Keep this
// maintenance separate from future reference-aware committed-object GC.
internal static class StorageMaintenance
{
    private const int MaxEntries = 1_000_000;
    private const int BatchSize = 256;
    private static readonly TimeSpan Grace = TimeSpan.FromHours(1);

    internal sealed record Inventory(bool Busy, long Objects, long ObjectBytes,
        long Pending, long PendingBytes, long ReclaimablePending, long ReclaimablePendingBytes,
        long Removed, long RemovedBytes, long CapacityBytes, long FreeBytes);

    private static bool Hex(string value, int length) =>
        value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static Inventory Inspect(FileBlobStore store, bool apply, CancellationToken ct)
    {
        using var lease = store.TryLockIngress(exclusive: true);
        if (lease is null) return new(true, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var cutoff = DateTime.UtcNow - Grace;
        long objects = 0, objectBytes = 0, pending = 0, pendingBytes = 0;
        long reclaimable = 0, reclaimableBytes = 0, removed = 0, removedBytes = 0;
        var batch = new List<(string Path, long Bytes)>(BatchSize);
        var shards = 0;
        foreach (var shard in Directory.EnumerateFileSystemEntries(store.Root))
        {
            ct.ThrowIfCancellationRequested();
            var prefix = Path.GetFileName(shard);
            if (++shards > 256 || !Hex(prefix, 2))
                throw new IOException("Invalid object shard layout.");
            LinuxPrivateFiles.RequirePrivateDirectory(shard);
            foreach (var path in Directory.EnumerateFileSystemEntries(shard))
            {
                ct.ThrowIfCancellationRequested();
                if (objects + pending >= MaxEntries)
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
                else
                {
                    if (!Hex(name, 64) || !name.StartsWith(prefix, StringComparison.Ordinal))
                        throw new IOException("Unexpected object store entry.");
                    objectBytes += LinuxPrivateFiles.RegularSize(path, BlobReference.MaxBytes, stored: true);
                    objects++;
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
            reclaimable, reclaimableBytes, removed, removedBytes, volume.TotalSize, volume.AvailableFreeSpace);
    }
}
