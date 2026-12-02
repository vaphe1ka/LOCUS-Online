using System.Runtime.InteropServices;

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
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(40)] public ulong Size;
    }
    #pragma warning restore CS0649

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Stat(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out Statx value);
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUid();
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
        const uint fields = 0x001 | 0x002 | 0x004 | 0x008 | 0x200;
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
