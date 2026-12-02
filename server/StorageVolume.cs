using System.Globalization;

namespace Locus.Server;

// An opt-in deployment contract. The kernel filesystem capacity, including
// metadata, quarantine, pending allocations and committed data, is the
// physical quota. Never emulate this with an O(object-count) request scan.
internal static class StorageVolume
{
    internal static void Require(string root,long reserve,string? configured)
    {
        if(configured is null)return; // ordinary private development
        if(!long.TryParse(configured,NumberStyles.None,CultureInfo.InvariantCulture,out var maximum)||
            maximum<=0||maximum-reserve<BlobReference.MaxBytes)
            throw new InvalidOperationException("Invalid object volume capacity budget.");
        var mounts=WorkerContainer.Mounts().ToArray();
        var exact=mounts.Where(m=>m.Target==root).ToArray();
        if(exact.Length!=1||exact[0].Root!="/"||exact[0].Type is not ("ext4" or "xfs")||
            mounts.Count(m=>m.Device==exact[0].Device)!=1||
            mounts.Any(m=>m.Target.StartsWith(root+"/",StringComparison.Ordinal)))
            throw new IOException("Object root must be a dedicated durable filesystem, without aliases or nested mounts.");
        var flags=exact[0].Options.Split(',');
        if(!flags.Contains("rw")||!flags.Contains("nosuid")||!flags.Contains("nodev")||!flags.Contains("noexec"))
            throw new IOException("Unsafe object volume mount options.");
        var capacity=new DriveInfo(root).TotalSize;
        if(capacity<=0||capacity>maximum||capacity-reserve<BlobReference.MaxBytes)
            throw new IOException("Object volume exceeds configured physical capacity or cannot fit one maximum object.");
    }
}
