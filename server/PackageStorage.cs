using System.Globalization;

namespace Locus.Server;

// No externally supplied Prepared JSON: only the in-process trusted
// preparation result can flow into durable storage.
internal static class PackageStorage
{
    internal sealed record StoredFile(string Name, BlobReference Blob);
    internal sealed record StoredPackage(int ProtocolVersion, bool Ok, string Kind,
        BlobReference Archive, PackagePreparation.Prepared Preparation, IReadOnlyList<StoredFile> Files, BlobReference? Thumbnail);

    internal static async Task<int> RunAsync(string archivePath, string stagePath, CancellationToken ct)
    {
        var result = await StoreAsync(archivePath, stagePath, ct);
        if (result is null)
        {
            WorkerProcess.Write(new WorkerContract.Rejection());
            return 2;
        }
        WorkerProcess.Write(result);
        return 0;
    }

    internal static async Task<StoredPackage?> StoreAsync(string archivePath, string stagePath, CancellationToken ct)
    {
        var store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
        var archive = WorkerContainer.SafePath(archivePath, false);
        var stage = WorkerContainer.SafePath(stagePath, true);
        store.RequireSeparate(archive);
        store.RequireSeparate(stage);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(6));
        var prepared = await PackagePreparation.PrepareAsync(archive, stage, budget.Token);
        if (prepared is null) return null;
        return await PersistAsync(store, archive, stage, prepared, budget.Token);
    }

    internal static async Task<StoredPackage> PersistAsync(IBlobStore store, string archive, string stage,
        PackagePreparation.Prepared prepared, CancellationToken ct)
    {
        var archiveRef = await PutFileAsync(store, archive, prepared.Archive, ct);
        var assets = new List<StoredFile>(prepared.Files.Count);
        foreach (var entry in prepared.Files)
            assets.Add(new(entry.Name, await PutFileAsync(store, Path.Combine(stage, entry.Name), entry.Content, ct)));
        // A failure can leave unreferenced complete objects, never a successful
        // receipt with missing objects. SQL publication is a later transaction.
        BlobReference? thumbnail=null;
        if(prepared.Background?.ThumbnailRgb is byte[] pixels)
        {
            if(pixels.Length!=WorkerMedia.ThumbnailBytes)throw new InvalidOperationException("Invalid thumbnail size.");
            var digest=new WorkerContract.Digest(pixels.Length,
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pixels)));
            using var raster=new MemoryStream(pixels,writable:false);
            thumbnail=await store.PutAsync(raster,digest,ct);
        }
        return new(1, true, "storedPackage", archiveRef, prepared, assets.AsReadOnly(),thumbnail);
    }

    internal static async Task<BlobReference> PutFileAsync(IBlobStore store, string path,
        WorkerContract.Digest digest, CancellationToken ct)
    {
        if (LinuxPrivateFiles.RegularSize(path, digest.Bytes) != digest.Bytes)
            throw new IOException("Object source size mismatch.");
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await store.PutAsync(file, digest, ct);
    }

    // Operator diagnostic/import primitives for trusted private files.
    // A raw blob is NOT a validated map, replay, or publication.
    internal static async Task<int> ObjectCommandAsync(string[] args, CancellationToken ct)
    {
        if (args.Length is 2 or 3 && args[0] == "scrub")
        {
            var scrubStore = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
            using var scrubBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            scrubBudget.CancelAfter(TimeSpan.FromMinutes(2));
            WorkerProcess.Write(await StorageMaintenance.ScrubAsync(scrubStore, args[1],
                args.Length == 3 ? args[2] : null, scrubBudget.Token));
            return 0;
        }
        if (args.Length is 1 or 2 && args[0] is "quarantine-orphans" or "sweep-orphans")
        {
            if (args.Length == 2 && args[1] != "--apply")
                throw new ArgumentException("Expected --apply.");
            var gcStore = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
            using var gcBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            gcBudget.CancelAfter(TimeSpan.FromMinutes(2));
            await using var gcDb = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
            if (!await Database.ReadyAsync(gcDb,gcBudget.Token)) throw new InvalidOperationException("Database schema not ready.");
            var result = await StorageMaintenance.CollectOrphansAsync(gcStore,gcDb,
                args[0] == "sweep-orphans", args.Length == 2, gcBudget.Token);
            WorkerProcess.Write(result);
            return 0;
        }
        if (args is ["restore-orphan", var orphanDigest])
        {
            var gcStore = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
            using var gcBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            gcBudget.CancelAfter(TimeSpan.FromMinutes(2));
            WorkerProcess.Write(await StorageMaintenance.RestoreOrphanAsync(gcStore,orphanDigest,gcBudget.Token));
            return 0;
        }
        if (args is ["release-raw"] or ["release-raw","--apply"])
        {
            var retentionStore = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
            using var retentionBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            retentionBudget.CancelAfter(TimeSpan.FromSeconds(30));
            await using var retentionDb = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
            if (!await Database.ReadyAsync(retentionDb,retentionBudget.Token))
                throw new InvalidOperationException("Database schema not ready.");
            WorkerProcess.Write(await RawRetention.RunAsync(retentionStore,retentionDb,args.Length==2,retentionBudget.Token));
            return 0;
        }
        if (args is ["reference-audit"])
        {
            var auditStore = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
            using var auditBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            auditBudget.CancelAfter(TimeSpan.FromMinutes(2));
            await using var db = Database.Connect(Environment.GetEnvironmentVariable("ConnectionStrings__Locus"));
            if (!await Database.ReadyAsync(db, auditBudget.Token)) throw new InvalidOperationException("Database schema not ready.");
            WorkerProcess.Write(await StorageMaintenance.AuditAsync(auditStore, db, auditBudget.Token));
            return 0;
        }
        if (args is ["inventory"] or ["reap-pending", "--apply"])
        {
            var maintenanceStore = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
            using var maintenanceBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            maintenanceBudget.CancelAfter(TimeSpan.FromMinutes(2));
            WorkerProcess.Write(StorageMaintenance.Inspect(maintenanceStore, args.Length == 2, maintenanceBudget.Token));
            return 0;
        }
        var put = args.Length == 4 && args[0] == "put";
        if (!put && !(args.Length == 3 && args[0] == "verify"))
            throw new ArgumentException("Invalid object command.");
        var hash = args[put ? 2 : 1];
        var length = long.Parse(args[put ? 3 : 2], NumberStyles.None, CultureInfo.InvariantCulture);
        var digest = new WorkerContract.Digest(length, hash);
        var reference = BlobReference.FromDigest(digest);
        var store = FileBlobStore.Open(Environment.GetEnvironmentVariable("LOCUS_OBJECT_ROOT"));
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        if (put)
        {
            var path = WorkerContainer.SafePath(args[1], false);
            store.RequireSeparate(path);
            reference = await PutFileAsync(store, path, digest, budget.Token);
        }
        else
        {
            await using var file = await store.OpenVerifiedAsync(digest, budget.Token);
        }
        WorkerProcess.Write(reference);
        return 0;
    }
}
