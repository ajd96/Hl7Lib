using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Hl7Lib.Sources;

/// <summary>
/// Opens files from folders that other systems can write to. Files are listed first and opened later, so a file could be
/// swapped for a symbolic link (or a named pipe, which would block for ever) in between; the checks here are made on the
/// file that was actually opened.
/// </summary>
internal static class SafeRead
{
    private const int BufferSize = 128 * 1024;

    /// <param name="path">The file.</param>
    /// <param name="root">
    /// When set, the file was found by listing this folder: refuse it if it, or a folder between it and the root, is a link.
    /// </param>
    public static FileStream Open(string path, string? root = null)
    {
        if (root is not null) ThrowIfLink(path);
        FileStream stream;
        try
        {
            stream = OperatingSystem.IsWindows() ? OpenManaged(path)
                : OperatingSystem.IsLinux() ? OpenLinux(path, noFollow: root is not null)
                : throw new PlatformNotSupportedException("Hl7Lib supports Windows and Linux."); // the numbers below are Linux's
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            stream = OpenManaged(path); // no C library to call: the checks before and after opening still apply
        }
        try
        {
            if (!stream.CanSeek) throw new IOException("Not a regular file.");
            if (root is not null)
            {
                // Windows does not allow an open file to be replaced, so checking again after opening is enough there.
                ThrowIfLink(path);
                string top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                for (string? dir = Path.GetDirectoryName(Path.GetFullPath(path)); dir is not null && dir.Length > top.Length; dir = Path.GetDirectoryName(dir))
                    ThrowIfLink(dir);
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Reads a whole stream, or returns null if it holds more than <paramref name="maxBytes"/>.</summary>
    public static async Task<byte[]?> ReadBoundedAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        using var result = new MemoryStream();
        byte[] buffer = new byte[BufferSize];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (result.Length + read > maxBytes) return null;
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }

    private static void ThrowIfLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Symbolic links are not followed.");
    }

    private static FileStream OpenManaged(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static FileStream OpenLinux(string path, bool noFollow)
    {
        bool arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 or Architecture.Armv6 or Architecture.Ppc64le;
        // Read-only. O_NONBLOCK makes opening a named pipe return at once; it has no effect on regular files.
        const int closeOnExec = 0x80000, nonBlock = 0x800;
        int noFollowFlag = arm ? 0x8000 : 0x20000;
        int flags = closeOnExec | nonBlock | (noFollow ? noFollowFlag : 0);
        byte[] name = Encoding.UTF8.GetBytes(path + "\0");

        int fd, error;
        do
        {
            fd = open(name, flags);
            error = fd < 0 ? Marshal.GetLastPInvokeError() : 0;
        }
        while (error == 4 /* EINTR */);

        if (fd < 0)
        {
            throw error switch
            {
                2 => new FileNotFoundException("The file no longer exists.", path),
                1 or 13 => new UnauthorizedAccessException("Access to the file is denied."),
                _ => new IOException($"The file could not be opened: {Marshal.GetPInvokeErrorMessage(error)}."),
            };
        }

        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            // The same check .NET makes when it opens a file for shared reading: fail if a .NET program is still writing it.
            if (IsLockedByAnother(handle, exclusive: false)) throw new IOException("The file is being used by another process.");
            return new FileStream(handle, FileAccess.Read, BufferSize, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Linux only: takes a lock on an open file, and returns true if another program holds one that conflicts. .NET's own check
    /// misses that on a mounted SMB share, where Linux answers "permission denied" instead of "would block".
    /// </summary>
    internal static bool IsLockedByAnother(SafeFileHandle handle, bool exclusive)
    {
        const int sharedLock = 1, exclusiveLock = 2, doNotWait = 4;
        // Any other error means the file system has no locks: carry on, as .NET does.
        return flock(handle, (exclusive ? exclusiveLock : sharedLock) | doNotWait) != 0
            && Marshal.GetLastPInvokeError() is 11 /* EWOULDBLOCK */ or 13 /* EACCES */;
    }

#pragma warning disable SYSLIB1054, IDE1006, CA5392 // Simple C calls; the names are the C library's, which is not a file beside the app.
    [DllImport("libc", SetLastError = true)]
    private static extern int open(byte[] path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(SafeFileHandle fd, int operation);
#pragma warning restore SYSLIB1054, IDE1006, CA5392
}
