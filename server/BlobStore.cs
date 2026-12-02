using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;

namespace Locus.Server;

internal sealed record BlobReference(string Key, long Bytes, string Sha256)
{
    internal const long MaxBytes = 320L * 1024 * 1024;

    internal static BlobReference FromDigest(WorkerContract.Digest digest)
    {
        if (digest.Bytes is < 1 or > MaxBytes || digest.Sha256.Length != 64 ||
            !digest.Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new ArgumentException("Invalid blob digest.");
        return new("sha256/" + digest.Sha256, digest.Bytes, digest.Sha256);
    }
}

// Distinguish invalid incoming bytes from a storage/integrity failure.
internal sealed class BlobContentMismatchException : IOException { }

// Content identity is independent of the backend. Put never replaces a key,
// and only succeeds after checking the exact bytes and durable commit.
// A verified read returns a stream at offset zero, owned by the caller.
internal interface IBlobStore
{
    Task<BlobReference> PutAsync(Stream source, WorkerContract.Digest expected, CancellationToken ct);
    Task<Stream> OpenVerifiedAsync(WorkerContract.Digest expected, CancellationToken ct);
}

internal interface IIngressBlobStore : IBlobStore
{
    IDisposable? TryLockIngress(bool exclusive);
}

// Private single-host Linux implementation. No worker may mount this root.
// Operator provisions a durable local filesystem and exclusive service UID.
internal sealed class FileBlobStore : IIngressBlobStore
{
    internal const string AllocationDirectory = ".allocation";
    private const long DefaultReserveBytes = 64L * 1024 * 1024;
    private readonly string root;
    private readonly long reserveBytes;
    private readonly uint? sharedGid;
    internal string Root => root;
    internal long ReserveBytes => reserveBytes;
    private FileBlobStore(string root, long reserveBytes,uint? sharedGid)
    {
        this.root = root;
        this.reserveBytes = reserveBytes;
        this.sharedGid=sharedGid;
    }

    internal static FileBlobStore Open(string? path)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("A private Linux object root is required.");
        var root = WorkerContainer.SafePath(path, true);
        var shared=LinuxPrivateFiles.SharedObjectGid();
        if(shared is uint group)
            _=LinuxPrivateFiles.RequireSharedDirectory(root,LinuxPrivateFiles.EffectiveUid(),group,false);
        else LinuxPrivateFiles.RequirePrivateDirectory(root);
        // A crash during offline restore leaves an explicit fail-closed marker.
        if (File.Exists(Path.Combine(root,".restore-incomplete")) ||
            Directory.Exists(Path.Combine(root,".restore-incomplete")))
            throw new IOException("Incomplete object restore; inspect offline.");
        var configured = Environment.GetEnvironmentVariable("LOCUS_OBJECT_RESERVE_BYTES");
        var reserve = DefaultReserveBytes;
        if (configured is not null &&
            (!long.TryParse(configured, NumberStyles.None, CultureInfo.InvariantCulture, out reserve) ||
                reserve < DefaultReserveBytes))
            throw new InvalidOperationException("Invalid object store free-space reserve.");
        StorageVolume.Require(root,reserve,Environment.GetEnvironmentVariable("LOCUS_OBJECT_VOLUME_MAX_BYTES"));
        return new(root, reserve,shared);
    }

    // Store and staging must not overlap: the extraction container may
    // write its stage, but must never see the store or one of its ancestors.
    internal void RequireSeparate(string path)
    {
        if (path == root || path.StartsWith(root + "/", StringComparison.Ordinal) ||
            root.StartsWith(path + "/", StringComparison.Ordinal))
            throw new InvalidOperationException("Object store and job input must not overlap.");
    }

    public IDisposable? TryLockIngress(bool exclusive) => sharedGid is uint group
        ? LinuxPrivateFiles.TryLockSharedDirectory(root,LinuxPrivateFiles.EffectiveUid(),group,false,exclusive)
        : LinuxPrivateFiles.TryLockDirectory(root,exclusive);

    private string Shard(BlobReference reference) => Path.Combine(root, reference.Sha256[..2]);

    // Root shared ownership is already held. A second, empty directory inode
    // serializes only capacity admission across every process and shard.
    // The kernel reserves blocks before releasing this gate; streaming never
    // holds it. Process death releases the gate and pending blocks stay visible
    // to the filesystem until bounded maintenance removes their file.
    private async Task<FileStream> ReserveAsync(string pending, long bytes, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var gatePath = Path.Combine(root, AllocationDirectory);
        Directory.CreateDirectory(gatePath, LinuxPrivateFiles.DirectoryMode);
        LinuxPrivateFiles.RequirePrivateDirectory(gatePath);
        if (Directory.EnumerateFileSystemEntries(gatePath).Any())
            throw new IOException("Unexpected allocation gate content.");
        LinuxPrivateFiles.SyncDirectory(root);
        Microsoft.Win32.SafeHandles.SafeFileHandle? gate;
        while ((gate = LinuxPrivateFiles.TryLockDirectory(gatePath, exclusive: true)) is null)
            await Task.Delay(20, ct);
        using (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (new DriveInfo(root).AvailableFreeSpace - reserveBytes < bytes)
                throw new IOException("Insufficient object store capacity.");
            var file = new FileStream(pending, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                BufferSize = 65536, UnixCreateMode = LinuxPrivateFiles.PendingMode
            });
            try
            {
                LinuxPrivateFiles.ReserveFileSpace(file.SafeFileHandle, bytes);
                if (new DriveInfo(root).AvailableFreeSpace < reserveBytes)
                    throw new IOException("Insufficient object store capacity after allocation.");
                return file;
            }
            catch
            {
                await file.DisposeAsync();
                File.Delete(pending);
                throw;
            }
        }
    }

    public async Task<BlobReference> PutAsync(Stream source, WorkerContract.Digest expected, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var reference = BlobReference.FromDigest(expected);
        ct.ThrowIfCancellationRequested();
        // Cover every writer, including private CLI and worker asset puts,
        // not only HTTP reservations. Pending-file maintenance takes the
        // exclusive counterpart of this shared directory lease.
        using var writer = TryLockIngress(exclusive: false) ??
            throw new IOException("Object store maintenance active.");
        var shard = Shard(reference);
        Directory.CreateDirectory(shard, LinuxPrivateFiles.DirectoryMode);
        LinuxPrivateFiles.RequirePrivateDirectory(shard);
        // Persist the shard entry even if another concurrent writer created it.
        LinuxPrivateFiles.SyncDirectory(root);
        var target = Path.Combine(shard, reference.Sha256);
        // Existing bytes do not need another allocation. Still verify the
        // incoming body, even if another user already owns the same digest.
        // Never allow mere knowledge of a hash to acknowledge an upload.
        if (File.Exists(target))
        {
            await CopyAndCheckAsync(source, null, reference, ct, incoming: true);
            await using var existing = await OpenVerifiedAsync(expected, ct);
            return reference;
        }
        var pending = Path.Combine(shard, ".pending-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var file = await ReserveAsync(pending, reference.Bytes, ct))
            {
                await CopyAndCheckAsync(source, file, reference, ct);
                await file.FlushAsync(ct);
                File.SetUnixFileMode(pending, LinuxPrivateFiles.ObjectMode);
                file.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            if (!LinuxPrivateFiles.Publish(pending, target))
            {
                // A competing commit or an existing object. Never trust its
                // mere presence, and never repair corruption by overwriting it.
                await using var existing = await OpenVerifiedAsync(expected, ct);
            }
            LinuxPrivateFiles.SyncDirectory(shard);
            return reference;
        }
        finally
        {
            // Crash leftovers have only private .pending-* names.
            // Maintenance cannot race this shared writer lease.
            File.Delete(pending);
        }
    }

    public async Task<Stream> OpenVerifiedAsync(WorkerContract.Digest expected, CancellationToken ct)
    {
        var reference = BlobReference.FromDigest(expected);
        ct.ThrowIfCancellationRequested();
        var shard = Shard(reference);
        LinuxPrivateFiles.RequirePrivateDirectory(shard);
        return await OpenVerifiedPathAsync(Path.Combine(shard, reference.Sha256), reference, ct);
    }

    internal static async Task<Stream> OpenVerifiedPathAsync(string path, BlobReference reference, CancellationToken ct)
    {
        if (LinuxPrivateFiles.RegularSize(path, reference.Bytes, stored: true) != reference.Bytes)
            throw new IOException("Stored object length mismatch.");
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            await CopyAndCheckAsync(file, null, reference, ct);
            file.Position = 0;
            return file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    private static async Task CopyAndCheckAsync(Stream source, Stream? destination,
        BlobReference expected, CancellationToken ct, bool incoming = false)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long total = 0;
            int count;
            // Read at most one byte beyond the expected size, including for
            // non-seekable request streams. Never allocate the whole object.
            while ((count = await source.ReadAsync(buffer.AsMemory(0,
                (int)Math.Min(65536, expected.Bytes - total + 1)), ct)) != 0)
            {
                total += count;
                if (total > expected.Bytes)
                    throw destination is not null || incoming ? new BlobContentMismatchException() :
                        new IOException("Stored object exceeds expected size.");
                hash.AppendData(buffer, 0, count);
                if (destination is not null)
                    await destination.WriteAsync(buffer.AsMemory(0, count), ct);
            }
            if (total != expected.Bytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != expected.Sha256)
                throw destination is not null || incoming ? new BlobContentMismatchException() :
                    new IOException("Stored object digest mismatch.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
