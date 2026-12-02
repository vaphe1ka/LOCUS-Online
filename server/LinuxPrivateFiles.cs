using System.Runtime.InteropServices;
using System.Globalization;

namespace Locus.Server;

// Linux fixed-width statx ABI. All paths must be in exclusively owned
// directories, never concurrently writable by a worker or untrusted user.
internal static class LinuxPrivateFiles
{
    internal const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    internal const UnixFileMode PendingMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    internal const UnixFileMode ObjectMode = UnixFileMode.UserRead;

    #pragma warning disable CS0649 // Native statx fills the structure.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(24)] public uint Gid;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
    }
    #pragma warning restore CS0649

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Stat(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out Statx value);
    [DllImport("libc", EntryPoint = "geteuid")]
    internal static extern uint EffectiveUid();
    [DllImport("libc", EntryPoint = "access", SetLastError = true)]
    private static extern int Access([MarshalAs(UnmanagedType.LPUTF8Str)] string path,int mode);
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(int fd, int operation);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int fd);
    [DllImport("libc", EntryPoint = "fallocate", SetLastError = true)]
    private static extern int Allocate(Microsoft.Win32.SafeHandles.SafeFileHandle fd,
        int mode, long offset, long length);
    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int fd);
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int Rename(int oldDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        int newDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string target, uint flags);

    private static Statx Read(string path)
    {
        const uint fields = 0x001 | 0x002 | 0x004 | 0x008 | 0x010 | 0x100 | 0x200;
        if (!OperatingSystem.IsLinux() ||
            Stat(-100, path, 0x100 | 0x800, fields, out var s) != 0 || (s.Mask & fields) != fields)
            throw new IOException("Cannot inspect private path.");
        return s;
    }

    internal static long RegularSize(string path, long max, bool stored = false)
    {
        var s = Read(path);
        if ((s.Mode & 0xf000) != 0x8000 || s.Links != 1 || s.Size == 0 ||
            max <= 0 || s.Size > (ulong)max ||
            (stored && (s.Uid != EffectiveUid() || (s.Mode & 0xfff) != (ushort)ObjectMode)))
            throw new IOException("Not an exclusive bounded regular file.");
        return (long)s.Size;
    }

    // Interrupted writes can be empty, but must still be private, bounded,
    // regular files with exactly one link. Never follow or remove a link.
    internal static long RequireScratchFile(string path, long max)
    {
        var s = Read(path);
        if ((s.Mode & 0xf000) != 0x8000 || s.Links != 1 || s.Uid != EffectiveUid() ||
            max <= 0 || s.Size > (ulong)max)
            throw new IOException("Unexpected scheduler scratch entry.");
        return (long)s.Size;
    }

    internal static void RequirePrivateDirectory(string path)
    {
        var s = Read(path);
        if (EffectiveUid() == 0 || (s.Mode & 0xf000) != 0x4000 ||
            s.Uid != EffectiveUid() || (s.Mode & 0xfff) != (ushort)DirectoryMode)
            throw new IOException("Storage directory must be private and operator-owned.");
    }

    internal static uint? SharedObjectGid()
    {
        var raw=Environment.GetEnvironmentVariable("LOCUS_OBJECT_SHARED_GID");
        return raw is null?null:ParseNonRootId(raw);
    }

    internal static uint ParseNonRootId(string? raw)
    {
        if(!uint.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||
            id==0||id==uint.MaxValue)throw new IOException("Invalid non-root storage UID/GID.");
        return id;
    }

    // The shared root inode is read-only to the API's supplementary group.
    // Shards, pending files and committed files remain owner-only.
    internal static string RequireSharedDirectory(string path,uint owner,uint group,
        bool client,bool socketDirectory=false)
    {
        var s=Read(path);
        var uid=EffectiveUid();
        if(uid==0||owner==0||group==0||(client?uid==owner:uid!=owner)||
            (s.Mode&0xf000)!=0x4000||s.Uid!=owner||s.Gid!=group||
            (s.Mode&0xfff)!=(socketDirectory?0x5e8:0x1e8)||
            (client&&(Access(path,5)!=0||Access(path,2)==0)))
            throw new IOException("Invalid shared storage or broker directory.");
        return FormattableString.Invariant($"{s.DeviceMajor}:{s.DeviceMinor}:{s.Inode}");
    }

    internal static void RequireApiDaemonIsolation(uint owner)
    {
        var uid=EffectiveUid();
        if(Access("/var/run/docker.sock",2)==0||Access("/run/docker.sock",2)==0||
            Access(FormattableString.Invariant($"/run/user/{uid}/docker.sock"),2)==0||
            Access(FormattableString.Invariant($"/run/user/{owner}/docker.sock"),2)==0)
            throw new IOException("API must not have Docker daemon access.");
    }

    [DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
    private static extern int Chmod([MarshalAs(UnmanagedType.LPUTF8Str)] string path,uint mode);

    internal static void ConfigureBrokerSocket(string path,uint owner,uint group)
    {
        var s=Read(path);
        if((s.Mode&0xf000)!=0xc000||s.Uid!=owner||s.Gid!=group)
            throw new IOException("Unexpected bound broker socket identity.");
        if(Chmod(path,0x1b0)!=0)
            throw new IOException("Cannot set broker socket mode.");
        RequireBrokerSocket(path,owner,group);
    }

    internal static void RequireBrokerSocket(string path,uint owner,uint group)
    {
        var s=Read(path);
        if((s.Mode&0xf000)!=0xc000||s.Uid!=owner||s.Gid!=group||(s.Mode&0xfff)!=0x1b0)
            throw new IOException("Invalid object broker socket.");
    }

    // Caller owns the broker directory's exclusive inode lock.
    internal static void RemoveStaleBrokerSocket(string path,uint owner,uint group)
    {
        const uint fields=0x001|0x002|0x008|0x010;
        if(Stat(-100,path,0x100|0x800,fields,out var s)!=0)
        {
            if(Marshal.GetLastPInvokeError()==2)return;
            throw new IOException("Cannot inspect broker socket.");
        }
        if((s.Mask&fields)!=fields||(s.Mode&0xf000)!=0xc000||s.Uid!=owner||s.Gid!=group)
            throw new IOException("Unexpected broker socket path.");
        File.Delete(path);
    }

    internal static void RequirePrivateSocket(string path)
    {
        RequirePrivateDirectory(Path.GetDirectoryName(path)!);
        var s=Read(path);
        if((s.Mode&0xf000)!=0xc000||s.Uid!=EffectiveUid()||(s.Mode&0xfff) is not (0x180 or 0x1b0))
            throw new IOException("Expected an owner-controlled Unix socket.");
    }

    // No replacement, even for two concurrent writers of the same object.
    // Unsupported filesystem/kernel fails closed; no non-atomic fallback.
    internal static bool Publish(string source, string target)
    {
        if (Rename(-100, source, -100, target, 1) == 0) return true; // RENAME_NOREPLACE
        if (Marshal.GetLastPInvokeError() == 17) return false; // EEXIST
        throw new IOException("Atomic object commit failed.");
    }

    // Local kernel ownership survives loss of a database connection. Lock
    // the directory inode itself, without adding a file to worker inputs.
    internal static Microsoft.Win32.SafeHandles.SafeFileHandle LockDirectory(string path) =>
        TryLockDirectory(path, exclusive: true) ?? throw new IOException("Private directory already owned.");

    // All ingress writers hold a shared root lock from admission through
    // finalization. Recovery takes the exclusive lock; no clock or DB
    // connection failure can steal a live writer's reservation.
    internal static Microsoft.Win32.SafeHandles.SafeFileHandle? TryLockDirectory(string path, bool exclusive)
    {
        RequirePrivateDirectory(path);
        return TryLockValidatedDirectory(path,exclusive);
    }

    internal static Microsoft.Win32.SafeHandles.SafeFileHandle? TryLockSharedDirectory(
        string path,uint owner,uint group,bool client,bool exclusive,bool socketDirectory=false)
    {
        _=RequireSharedDirectory(path,owner,group,client,socketDirectory);
        return TryLockValidatedDirectory(path,exclusive);
    }

    private static Microsoft.Win32.SafeHandles.SafeFileHandle? TryLockValidatedDirectory(string path,bool exclusive)
    {
        var fd = Open(path, 0x10000 | 0x20000 | 0x80000);
        if (fd < 0) throw new IOException("Cannot open private directory.");
        var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)fd, true);
        if (Flock(fd, (exclusive ? 2 : 1) | 4) == 0) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error == 11) return null; // Linux EWOULDBLOCK
        throw new IOException("Cannot lock private directory.");
    }

    // Require real kernel block reservation (KEEP_SIZE). Unsupported
    // filesystems and ENOSPC fail closed, never silently use sparse files.
    internal static void ReserveFileSpace(Microsoft.Win32.SafeHandles.SafeFileHandle file, long bytes)
    {
        if (bytes <= 0 || Allocate(file, 1, 0, bytes) != 0)
            throw new IOException("Cannot reserve object storage blocks.");
    }

    internal static void SyncDirectory(string path)
    {
        var fd = Open(path, 0x10000 | 0x20000 | 0x80000); // O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC
        if (fd < 0) throw new IOException("Cannot open storage directory.");
        try
        {
            if (Fsync(fd) != 0) throw new IOException("Cannot synchronize storage directory.");
        }
        finally { _ = Close(fd); }
    }
}
