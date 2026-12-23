using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Hl7Lib.Output;

/// <summary>
/// File operations that .NET does not offer: renaming without ever replacing a file, reaching a file without passing
/// through a link, and asking whether another program is still writing a file.
/// </summary>
internal static class NativeFiles
{
    private const int ENOENT = 2, EACCES = 13, EEXIST = 17, ENOTDIR = 20, ELOOP = 40;
    private const int CurrentFolder = -100; // AT_FDCWD
    private const int CloseOnExec = 0x80000, NonBlock = 0x800;

    private static readonly bool Arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 or Architecture.Armv6 or Architecture.Ppc64le;
    private static readonly int NoFollow = Arm ? 0x8000 : 0x20000;
    private static readonly int FolderOnly = Arm ? 0x4000 : 0x10000;

    // ----- Linux: renaming -----

    /// <summary>
    /// Linux only: renames a file in one step that fails if the target exists. (.NET looks first and then renames, so a file
    /// another program creates in between is replaced.) Returns null when neither the kernel nor the file system can do it.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static bool? TryRenameNoReplace(string source, string target)
    {
        byte[] from = Name(source), to = Name(target);
        try
        {
            const uint noReplace = 1;
            if (renameat2(CurrentFolder, from, CurrentFolder, to, noReplace) == 0) return true;
            if (Marshal.GetLastPInvokeError() == EEXIST) return false;
        }
        catch (EntryPointNotFoundException)
        {
            // An old C library.
        }
        try
        {
            // File systems without that kind of rename (NFS) have hard links, which never replace a file either.
            if (link(from, to) != 0) return Marshal.GetLastPInvokeError() == EEXIST ? false : null;
            _ = unlink(from);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Makes a rename in this folder survive a power cut. Linux only; does nothing where it is not supported.</summary>
    public static void FlushFolder(string folder)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            using var handle = new SafeFileHandle(open(Name(folder), CloseOnExec | FolderOnly), ownsHandle: true);
            if (!handle.IsInvalid) _ = fsync(handle);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Nothing to call.
        }
    }

    // ----- Linux: opening -----

    /// <summary>Linux only: opens a file for reading, without waiting if it is a named pipe.</summary>
    [SupportedOSPlatform("linux")]
    public static SafeFileHandle OpenRead(string path) => Opened(Retry(() => open(Name(path), CloseOnExec | NonBlock)), path);

    /// <summary>Linux only: opens a file inside a folder for reading. Fails if it, or a folder on the way to it, is a link.</summary>
    [SupportedOSPlatform("linux")]
    public static SafeFileHandle OpenReadBeneath(string root, string path)
    {
        using var folder = OpenFolderOf(root, path);
        return Opened(Retry(() => openat(folder, Name(Path.GetFileName(path)), CloseOnExec | NonBlock | NoFollow)), path);
    }

    /// <summary>
    /// Opens the folder a file is in, one step at a time from the root, refusing links. What is done with the handle happens
    /// in that folder, even if the path is changed to lead somewhere else.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private static SafeFileHandle OpenFolderOf(string root, string path)
    {
        string top = Path.GetFullPath(root);
        var folder = Opened(Retry(() => open(Name(top), CloseOnExec | FolderOnly)), top);
        string? relative = Path.GetDirectoryName(Path.GetRelativePath(top, Path.GetFullPath(path)));
        foreach (string part in (relative ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var parent = folder;
            try
            {
                folder = Opened(Retry(() => openat(parent, Name(part), CloseOnExec | FolderOnly | NoFollow)), path);
            }
            finally
            {
                parent.Dispose();
            }
        }
        return folder;
    }

    private static int Retry(Func<int> call)
    {
        int result;
        do result = call();
        while (result < 0 && Marshal.GetLastPInvokeError() == 4 /* EINTR */);
        return result;
    }

    private static SafeFileHandle Opened(int fd, string path) =>
        fd >= 0 ? new SafeFileHandle(fd, ownsHandle: true) : throw Error(Marshal.GetLastPInvokeError(), path, "opened");

    private static Exception Error(int error, string path, string action) => error switch
    {
        ENOENT => new FileNotFoundException("The file no longer exists.", path),
        1 or EACCES => new UnauthorizedAccessException("Access to the file is denied."),
        ELOOP or ENOTDIR => new IOException("Symbolic links are not followed."),
        _ => new IOException($"The file could not be {action}: {Marshal.GetPInvokeErrorMessage(error)}."),
    };

    // ----- Deleting -----

    /// <summary>
    /// Deletes a file, or an empty folder, inside a folder. Fails if a folder on the way to it is a link, even one put there
    /// a moment ago: the path must not lead the clean-up somewhere else.
    /// </summary>
    public static void DeleteBeneath(string root, string path, bool folder = false)
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                using var parent = OpenFolderOf(root, path);
                const int removeFolder = 0x200;
                if (unlinkat(parent, Name(Path.GetFileName(path)), folder ? removeFolder : 0) != 0)
                    throw Error(Marshal.GetLastPInvokeError(), path, "deleted");
                return;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // No C library to call: check, then delete.
            }
        }
        // While a folder is open without sharing for deletion, Windows lets nobody rename or replace it or a folder above it.
        using var held = OperatingSystem.IsWindows() ? HoldFolder(Path.GetDirectoryName(Path.GetFullPath(path))!) : null;
        ThrowIfLinkBetween(root, path);
        if (folder) Directory.Delete(path);
        else File.Delete(path);
    }

    /// <summary>Refuses a path when a folder between it and the root is a link.</summary>
    public static void ThrowIfLinkBetween(string root, string path)
    {
        string top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (string? dir = Path.GetDirectoryName(Path.GetFullPath(path)); dir is not null && dir.Length > top.Length; dir = Path.GetDirectoryName(dir))
            ThrowIfLink(dir);
    }

    public static void ThrowIfLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Symbolic links are not followed.");
    }

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle HoldFolder(string folder)
    {
        const uint readAttributes = 0x80, shareReadWrite = 3, openExisting = 3, backupSemantics = 0x02000000, openLink = 0x00200000;
        string name = Path.GetFullPath(folder);
        // Without this prefix, Windows refuses paths over 260 characters. .NET adds it itself in its own calls.
        if (!name.StartsWith(@"\\?\", StringComparison.Ordinal) && !name.StartsWith(@"\\.\", StringComparison.Ordinal))
            name = name.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + name[2..] : @"\\?\" + name;
        var handle = CreateFileW(name, readAttributes | 1 /* list */, shareReadWrite, 0, openExisting, backupSemantics | openLink, 0);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new IOException($"The folder could not be opened: {Marshal.GetPInvokeErrorMessage(error)}");
    }

    // ----- Linux: is somebody writing it? -----

    // Local file systems only. Network ones refuse a lease for reasons of their own, which would look like a writer.
    // ext2-4, XFS, Btrfs, tmpfs, overlayfs, ZFS, F2FS
    private static readonly HashSet<uint> LeaseFileSystems = [0xEF53, 0x58465342, 0x9123683E, 0x01021994, 0x794C7630, 0x2FC12FC1, 0xF2F52010];

    /// <summary>
    /// Linux only: true if any program has the file open for writing. The kernel grants a "read lease" only when nobody has.
    /// False when it cannot tell: on network shares, and for files of another account (unless root).
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static bool IsBeingWritten(SafeFileHandle file)
    {
        const int setLease = 1024, setSignal = 10, readLock = 0, unlock = 2, ignoredSignal = 23, eAgain = 11;
        byte[] info = new byte[512];
        if (fstatfs(file, info) != 0 || !LeaseFileSystems.Contains((uint)BitConverter.ToUInt64(info))) return false;

        // While the lease is held, a program opening the file for writing would send this process SIGIO, which ends it.
        // SIGURG is ignored unless asked for. The lease is given back at once.
        if (fcntl(file, setSignal, ignoredSignal) != 0) return false;
        if (fcntl(file, setLease, readLock) != 0) return Marshal.GetLastPInvokeError() == eAgain;
        _ = fcntl(file, setLease, unlock);
        return false;
    }

    /// <summary>
    /// Linux only: takes a lock on an open file, and returns true if another program holds one that conflicts. .NET's own check
    /// misses that on a mounted SMB share, where Linux answers "permission denied" instead of "would block".
    /// </summary>
    public static bool IsLockedByAnother(SafeFileHandle handle, bool exclusive)
    {
        const int sharedLock = 1, exclusiveLock = 2, doNotWait = 4;
        // Any other error means the file system has no locks: carry on, as .NET does.
        return flock(handle, (exclusive ? exclusiveLock : sharedLock) | doNotWait) != 0
            && Marshal.GetLastPInvokeError() is 11 /* EWOULDBLOCK */ or EACCES;
    }

    private static byte[] Name(string path) => path.Contains('\0', StringComparison.Ordinal)
        ? throw new ArgumentException("A path cannot contain a null character.", nameof(path))
        : Encoding.UTF8.GetBytes(path + "\0");

#pragma warning disable SYSLIB1054, IDE1006, CA5392 // Simple C calls; the names are the C library's, which is not a file beside the app.
    [DllImport("libc", SetLastError = true)]
    private static extern int open(byte[] path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int openat(SafeFileHandle folder, byte[] path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int unlinkat(SafeFileHandle folder, byte[] path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int renameat2(int fromFolder, byte[] from, int toFolder, byte[] to, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int link(byte[] from, byte[] to);

    [DllImport("libc", SetLastError = true)]
    private static extern int unlink(byte[] path);

    [DllImport("libc", SetLastError = true)]
    private static extern int fsync(SafeFileHandle fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(SafeFileHandle fd, int command, int argument);

    [DllImport("libc", SetLastError = true)]
    private static extern int fstatfs(SafeFileHandle fd, byte[] info);

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(SafeFileHandle fd, int operation);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
#pragma warning restore SYSLIB1054, IDE1006, CA5392
}
