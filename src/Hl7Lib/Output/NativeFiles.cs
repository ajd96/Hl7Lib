using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Hl7Lib.Transfer;
using Microsoft.Win32.SafeHandles;

namespace Hl7Lib.Output;

/// <summary>
/// File operations that .NET does not offer: renaming without ever replacing a file, reaching a file without passing
/// through a link, and asking whether another program is still writing a file.
/// </summary>
internal static class NativeFiles
{
    private const int ENOENT = 2, EACCES = 13, EEXIST = 17, ENOTDIR = 20, ELOOP = 40;

    /// <summary>The error code of .NET on Linux when another program has the file open and does not share it (EWOULDBLOCK).</summary>
    public const int InUse = 11;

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
            if (link(from, to) != 0)
            {
                if (Marshal.GetLastPInvokeError() != EEXIST) return null;
                // When the server's first answer is lost, the link is asked for again, and is then in its own way.
                if (Status(source, askServer: true) is not { } file || Status(target, askServer: true) != file) return false;
            }
            _ = unlink(from);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Makes a rename in this folder survive a power cut: until then, only the temporary name may be on the disk. Returns false
    /// where that is not supported, as on some network shares.
    /// </summary>
    public static bool FlushFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint addFile = 2; // the only right that is certain: a file was just added here
            const int notSupported = 1;
            string? share = NetworkPaths.GetShareRoot(folder);
            if (share is not null && SharesWithoutFolderFlush.ContainsKey(share)) return false;
            using var handle = Open(folder, addFile, ShareAll);
            if (handle.IsInvalid) return false;
            return FlushTurns.Flush(folder, () =>
            {
                if (FlushFileBuffers(handle)) return true;
                if (Marshal.GetLastPInvokeError() == notSupported && share is not null) SharesWithoutFolderFlush.TryAdd(share, true);
                return false;
            });
        }
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            using var handle = new SafeFileHandle(open(Name(folder), CloseOnExec | FolderOnly), ownsHandle: true);
            return !handle.IsInvalid && fsync(handle) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false; // nothing to call
        }
    }

    /// <summary>
    /// Shares for which Windows said that it cannot flush their folders; it says so for every SMB share. Opening the folder first
    /// would take a request to the server for every file that is written.
    /// </summary>
    private static readonly ConcurrentDictionary<string, bool> SharesWithoutFolderFlush = new(StringComparer.OrdinalIgnoreCase);

    // ----- Linux: who is it? -----

    private sealed record Account(uint Id, string Name);

    private static Account? s_account;

    /// <summary>
    /// The name of the account the process runs as. .NET reads the system's list of accounts each time it is asked, which can
    /// even mean asking a server, so the name is kept for as long as the process has the same account.
    /// </summary>
    public static string LinuxAccount()
    {
        if (!OperatingSystem.IsLinux()) return Environment.UserName;
        try
        {
            uint id = geteuid();
            if (s_account is { } known && known.Id == id) return known.Name;
            string name = Environment.UserName;
            s_account = new(id, name);
            return name;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return Environment.UserName; // no C library to ask
        }
    }

    // ----- Linux: which file is it? -----

    /// <summary>What tells a file from every other file, whatever it is called.</summary>
    internal readonly record struct FileStatus(ulong Number, ulong Device);

    /// <summary>Linux only: what tells an open file from every other one, or null when that cannot be told.</summary>
    public static FileStatus? IdentityOf(SafeFileHandle file) => OperatingSystem.IsLinux() ? Status(string.Empty, file) : null;

    /// <summary>Linux only: what is equal for two paths only if they lead to the same file, or null when that cannot be told.</summary>
    public static FileStatus? IdentityOf(string path, bool askServer = false) => OperatingSystem.IsLinux() ? Status(path, askServer: askServer) : null;

    /// <summary>True when the path no longer leads to the open file: it was deleted, or renamed and perhaps replaced. False when that cannot be told.</summary>
    public static bool IsNoLongerAt(string path, FileStatus? file)
    {
        if (!OperatingSystem.IsLinux()) return false; // Windows does not allow it while the file is open
        return file is { } open && Status(path) is { } now ? now != open : SafeFile.IsGone(path);
    }

    /// <summary>
    /// Linux only: a file or, with an empty path, an open file. With <paramref name="askServer"/>, what a network share said a
    /// moment ago is not used. Null when it cannot tell.
    /// </summary>
    private static FileStatus? Status(string path, SafeFileHandle? file = null, bool askServer = false)
    {
        const int emptyPath = 0x1000, noFollow = 0x100, forceSync = 0x2000;
        const uint number = 0x100;
        byte[] info = new byte[256]; // struct statx, which is the same on every processor
        int sync = askServer ? forceSync : 0;
        try
        {
            int result = file is null
                ? statx(CurrentFolder, Name(path), noFollow | sync, number, info)
                : statx(file, Name(path), emptyPath | sync, number, info);
            return result != 0 ? null : new(BitConverter.ToUInt64(info, 32), BitConverter.ToUInt64(info, 136));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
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
        ThrowIfLinkBetween(root, path);
        if (OperatingSystem.IsWindows())
        {
            DeleteOnWindows(root, path, folder);
            return;
        }
        if (folder) Directory.Delete(path);
        else File.Delete(path);
    }

    /// <summary>
    /// Deletes what was opened, not what the path leads to by now: an empty folder can become a junction, and a folder again, at any
    /// moment, even while it is open.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void DeleteOnWindows(string root, string path, bool folder)
    {
        const int dispositionInfo = 4, dispositionInfoEx = 21;
        const uint delete = 0x10000, isFolder = 0x10;
        using var handle = Open(path, delete | ReadAttributes, ShareAll);
        if (handle.IsInvalid) throw WindowsError(Marshal.GetLastPInvokeError(), path);
        ThrowIfElsewhere(root, path, handle);
        if (!GetFileInformationByHandleEx(handle, AttributeTagInfo, out var info, 8)) throw WindowsError(Marshal.GetLastPInvokeError(), path);
        if (((info.Attributes & isFolder) != 0) != folder) throw new IOException(folder ? "It is not a folder." : "It is not a file.");

        int how = 3; // delete it, and let go of its name at once, as .NET does
        if (SetFileInformationByHandle(handle, dispositionInfoEx, ref how, 4)) return;
        if (Marshal.GetLastPInvokeError() is 1 or 50 or 87 or 120)
        {
            // FAT, or an older server: it can only be deleted the old way.
            how = 1;
            if (SetFileInformationByHandle(handle, dispositionInfo, ref how, 1)) return;
        }
        throw WindowsError(Marshal.GetLastPInvokeError(), path);
    }

    private static Exception WindowsError(int error, string path) => error switch
    {
        2 or 3 => new FileNotFoundException("The file no longer exists.", path),
        5 => new UnauthorizedAccessException("Access to the file is denied."),
        _ => new IOException(Marshal.GetPInvokeErrorMessage(error), unchecked((int)0x80070000) | error),
    };

    /// <summary>
    /// Refuses an open file that is not where its path says, because a folder on the way was a link when it was opened. Looking at the
    /// folders cannot tell for certain: they can be links for a moment only.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void ThrowIfElsewhere(string root, string path, SafeFileHandle file)
    {
        string top = Path.GetFullPath(root), relative = Path.GetRelativePath(top, Path.GetFullPath(path));
        // On a network share, asking where the folder is takes about as long as reading a small file. So that is done again only when
        // the file is not in the place that was found for the file before.
        if (s_lastRoot is { } last && last.Path == top && IsIn(last) == true) return;
        var now = RealFolder.Of(top);
        s_lastRoot = now;
        if (IsIn(now) == false) throw new IOException("Symbolic links are not followed.");

        bool? IsIn(RealFolder folder)
        {
            foreach (var (form, realTop) in folder.Names)
            {
                if (realTop is not null && NameOf(file, form) is { } real)
                    return string.Equals(real, Path.Join(realTop, relative), StringComparison.OrdinalIgnoreCase);
            }
            return null; // Windows cannot tell
        }
    }

    /// <summary>The folder that a file was last read from or deleted in.</summary>
    private static volatile RealFolder? s_lastRoot;

    /// <summary>A folder and where it really is, in one or two forms.</summary>
    private sealed record RealFolder(string Path, (uint Form, string? Name)[] Names)
    {
        [SupportedOSPlatform("windows")]
        public static RealFolder Of(string path)
        {
            const uint asOpened = 8, withoutDriveLetter = 2;
            using var folder = Open(path, ReadAttributes, ShareAll, followLink: true);
            if (folder.IsInvalid) throw WindowsError(Marshal.GetLastPInvokeError(), path);
            // Names in full need the right to list every folder above, which a network share may refuse.
            return new(path, [(withoutDriveLetter, NameOf(folder, withoutDriveLetter)), (withoutDriveLetter | asOpened, NameOf(folder, withoutDriveLetter | asOpened))]);
        }
    }

    /// <summary>Where an open file or folder really is. Null where Windows cannot tell, as on some virtual disks.</summary>
    [SupportedOSPlatform("windows")]
    private static string? NameOf(SafeFileHandle handle, uint form)
    {
        char[] name = new char[512];
        while (true)
        {
            uint length = GetFinalPathNameByHandleW(handle, name, (uint)name.Length, form);
            if (length == 0) return null;
            if (length < name.Length) return new string(name, 0, (int)length);
            name = new char[length + 1];
        }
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
        if (IsLink(path, File.GetAttributes(path))) throw new IOException("Symbolic links are not followed.");
    }

    /// <summary>
    /// True for symbolic links and junctions. On Windows, "reparse point" does not always mean a link: files on a volume with
    /// Data Deduplication and files that OneDrive or Azure File Sync keep in the cloud are marked that way too, and must not be
    /// passed over as if they were links.
    /// </summary>
    public static bool IsLink(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0) return false;
        if (!OperatingSystem.IsWindows()) return true;
        const uint standsForAnotherPath = 0x20000000;
        using var handle = Open(path, ReadAttributes, ShareAll);
        // When Windows does not say what it is, treat it as a link.
        return handle.IsInvalid || !GetFileInformationByHandleEx(handle, AttributeTagInfo, out var info, 8) || (info.ReparseTag & standsForAnotherPath) != 0;
    }

    /// <summary>Windows only: true when another program has the file open and does not let it be renamed, replaced or deleted.</summary>
    [SupportedOSPlatform("windows")]
    public static bool IsHeldOpen(string path)
    {
        const uint delete = 0x10000;
        const int sharingViolation = 32;
        using var handle = Open(path, delete, ShareAll);
        return handle.IsInvalid && Marshal.GetLastPInvokeError() == sharingViolation;
    }

    private const uint ReadAttributes = 0x80, ShareAll = 7;
    private const int AttributeTagInfo = 9;

    /// <summary>Opens a file or folder; a link itself, unless it is to be followed. The handle is invalid if that fails.</summary>
    [SupportedOSPlatform("windows")]
    private static SafeFileHandle Open(string path, uint access, uint share, bool followLink = false)
    {
        const uint openExisting = 3, backupSemantics = 0x02000000, openLink = 0x00200000;
        string name = Path.GetFullPath(path);
        // Without this prefix, Windows refuses paths over 260 characters. .NET adds it itself in its own calls.
        if (!name.StartsWith(@"\\?\", StringComparison.Ordinal) && !name.StartsWith(@"\\.\", StringComparison.Ordinal))
            name = name.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + name[2..] : @"\\?\" + name;
        return CreateFileW(name, access, share, 0, openExisting, followLink ? backupSemantics : backupSemantics | openLink, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag
    {
        public uint Attributes;
        public uint ReparseTag;
    }

    // ----- Linux: is somebody writing it? -----

    // Local file systems only. Network ones refuse a lease for reasons of their own, which would look like a writer.
    // ext2-4, XFS, Btrfs, tmpfs, overlayfs, ZFS, F2FS, Bcachefs, NTFS, exFAT, FAT, and those that a program provides (FUSE), such as NTFS-3G
    private static readonly HashSet<uint> LeaseFileSystems =
        [0xEF53, 0x58465342, 0x9123683E, 0x01021994, 0x794C7630, 0x2FC12FC1, 0xF2F52010, 0xCA451A4E, 0x7366746E, 0x2011BAB0, 0x4D44, 0x65735546];

    /// <summary>
    /// Linux only: true if any program has the file open for writing. The kernel grants a "read lease" only when nobody has.
    /// False when it cannot tell: on network shares, and for files of another account (unless root).
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static bool IsBeingWritten(SafeFileHandle file)
    {
        const int setLease = 1024, setSignal = 10, readLock = 0, unlock = 2, ignoredSignal = 23, eAgain = 11;
        // While the lease is held, a program opening the file for writing would send this process SIGIO, which ends it.
        // SIGURG is ignored unless asked for. The lease is given back at once.
        if (fcntl(file, setSignal, ignoredSignal) != 0) return false;
        if (fcntl(file, setLease, readLock) == 0)
        {
            _ = fcntl(file, setLease, unlock);
            return false;
        }
        if (Marshal.GetLastPInvokeError() != eAgain) return false;
        // Asked last: on a network share it takes another request to the server.
        byte[] info = new byte[512];
        return fstatfs(file, info) == 0 && LeaseFileSystems.Contains((uint)BitConverter.ToUInt64(info));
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

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int folder, byte[] path, int flags, uint mask, byte[] info);

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(SafeFileHandle fd, byte[] path, int flags, uint mask, byte[] info);

    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(SafeFileHandle fd, int command, int argument);

    [DllImport("libc", SetLastError = true)]
    private static extern int fstatfs(SafeFileHandle fd, byte[] info);

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(SafeFileHandle fd, int operation);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle file);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out AttributeTag info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref int info, int size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] name, uint length, uint form);
#pragma warning restore SYSLIB1054, IDE1006, CA5392
}
