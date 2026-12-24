using Hl7Lib.Output;
using Microsoft.Win32.SafeHandles;

namespace Hl7Lib.Sources;

/// <summary>
/// Opens files from folders that other systems can write to. Files are listed first and opened later, so a file could be
/// swapped for a symbolic link (or a named pipe, which would block for ever) in between; the checks here are made on the
/// file that was actually opened. A file another program still has open for writing is refused: it may be half finished.
/// </summary>
internal static class SafeRead
{
    /// <summary>
    /// Up to this size a file is read, or written, on the calling thread. That takes a few microseconds, less than handing it to
    /// another thread and back; opening the file and flushing it to disk happen on the calling thread anyway.
    /// </summary>
    public const int SmallFile = 64 * 1024;

    /// <summary>Opens a file without a buffer: read it in large pieces.</summary>
    /// <param name="path">The file.</param>
    /// <param name="root">
    /// When set, the file was found by listing this folder: refuse it if it, or a folder between it and the root, is a link.
    /// </param>
    public static FileStream Open(string path, string? root = null) => Open(path, root, out _, withDate: false);

    /// <summary>
    /// Opens a file, and gives the date it had then for <see cref="HasChanged"/>. Without <paramref name="withDate"/> the date is not
    /// asked for if that takes another request to a network share.
    /// </summary>
    public static FileStream Open(string path, string? root, out DateTime date, bool withDate = true)
    {
        date = default;
        if (root is not null) NativeFiles.ThrowIfLink(path);
        FileStream stream;
        try
        {
            stream = OperatingSystem.IsWindows() ? OpenManaged(path)
                : OperatingSystem.IsLinux() ? OpenLinux(path, root, out date)
                : throw new PlatformNotSupportedException("Hl7Lib supports Windows and Linux."); // the numbers in NativeFiles are Linux's
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            stream = OpenManaged(path); // no C library to call: the checks before and after opening still apply
        }
        try
        {
            if (!stream.CanSeek || stream.SafeFileHandle.Type != FileHandleType.RegularFile) throw new IOException("Not a regular file.");
            if (date == default && withDate) date = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            if (root is not null)
            {
                NativeFiles.ThrowIfLink(path);
                NativeFiles.ThrowIfLinkBetween(root, path);
                // The folders may have been links only while the file was opened. On Linux it was reached without following any.
                if (OperatingSystem.IsWindows()) NativeFiles.ThrowIfElsewhere(root, path, stream.SafeFileHandle);
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Linux only: true if a program has changed the file since it was opened and read. When a sender writes a new message over the
    /// old one, half a message may have been read, which looks like a whole one. (Windows does not let anyone write a file while it
    /// is open here.)
    /// </summary>
    public static bool HasChanged(FileStream file, long bytesRead, DateTime date)
    {
        if (!OperatingSystem.IsLinux()) return false;
        if (file.Length > bytesRead || File.GetLastWriteTimeUtc(file.SafeFileHandle) != date) return true;
        try
        {
            return NativeFiles.IsBeingWritten(file.SafeFileHandle);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false; // no C library to call
        }
    }

    /// <summary>
    /// Reads a whole file, or returns null if it holds more than <paramref name="maxBytes"/>. One that is not small is only read
    /// once <paramref name="turn"/> has completed, so that several of them together do not fill memory.
    /// </summary>
    /// <exception cref="IOException">The file cannot be read, or is changed again each time.</exception>
    public static async Task<ReadOnlyMemory<byte>?> ReadFileAsync(string path, string? root, long maxBytes, CancellationToken ct, Task? turn = null)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            var file = Open(path, root, out var date, withDate: !OperatingSystem.IsWindows()); // HasChanged needs none on Windows
            await using (file.ConfigureAwait(false))
            {
                if (turn is not null && file.Length > SmallFile) await turn.WaitAsync(ct).ConfigureAwait(false);
                if (file.Length > maxBytes) return null;
                var read = await ReadBoundedAsync(file, maxBytes, ct).ConfigureAwait(false);
                if (read is not { } bytes || !HasChanged(file, bytes.Length, date)) return read;
            }
        }
        throw new IOException("The file was changed while it was being read.");
    }

    /// <summary>Reads a whole stream, or returns null if it holds more than <paramref name="maxBytes"/>.</summary>
    public static async Task<ReadOnlyMemory<byte>?> ReadBoundedAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        // The length is only a hint: the file can still change. One byte more, so that the end is found without a larger buffer.
        long expected = stream.CanSeek ? Math.Clamp(stream.Length - stream.Position, 0, Math.Max(maxBytes, 0)) + 1 : 4096;
        if (expected > Array.MaxLength) throw new IOException("The file is too large to hold in memory.");
        byte[] buffer = new byte[expected];
        int length = 0;
        while (true)
        {
            if (length == buffer.Length)
            {
                if (length == Array.MaxLength) throw new IOException("The file is too large to hold in memory.");
                Array.Resize(ref buffer, (int)Math.Min(Math.Max(length * 2L, 4096), Array.MaxLength));
            }
            int read = await ReadAsync(stream, buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (read == 0) return buffer.AsMemory(0, length);
            length += read;
            if (length > maxBytes) return null;
        }
    }

    /// <summary>Reads from a stream; on Linux, where .NET would use another thread for it, a small file is read on this one.</summary>
    public static ValueTask<int> ReadAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || stream is not FileStream || buffer.Length > SmallFile + 1) return stream.ReadAsync(buffer, ct);
        ct.ThrowIfCancellationRequested();
        return new(stream.Read(buffer.Span));
    }

    private static FileStream OpenManaged(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.Asynchronous | FileOptions.SequentialScan);

    /// <summary>
    /// A new process holds everything its parent has open until its own program starts, so a finished file can look
    /// unfinished for a moment after any program is started; on a busy computer, for a tenth of a second. Look again, for up to
    /// about a third of a second, before refusing it.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static bool IsStillBeingWritten(SafeFileHandle handle, out DateTime date)
    {
        for (int look = 0; ; look++)
        {
            date = File.GetLastWriteTimeUtc(handle); // before asking, so that no change after that is missed
            if (!NativeFiles.IsBeingWritten(handle)) return false;
            if (look == 5) return true;
            Thread.Sleep(10 << look);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static FileStream OpenLinux(string path, string? root, out DateTime date)
    {
        SafeFileHandle handle = root is null ? NativeFiles.OpenRead(path) : NativeFiles.OpenReadBeneath(root, path);
        try
        {
            // The first is the check .NET makes when it opens a file for shared reading: fail if a .NET program is still
            // writing it. Other programs take no lock, so ask the kernel about them.
            if (NativeFiles.IsLockedByAnother(handle, exclusive: false) || IsStillBeingWritten(handle, out date))
                throw new IOException("The file is being used by another process.");
            return new FileStream(handle, FileAccess.Read, bufferSize: 0, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}
