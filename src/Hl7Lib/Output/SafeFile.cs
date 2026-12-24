namespace Hl7Lib.Output;

/// <summary>What to do when the target file already exists.</summary>
public enum OverwritePolicy
{
    /// <summary>
    /// Keep the existing file and add a suffix to the new one: <c>name_1.hl7</c>, <c>name_2.hl7</c>... After 99 of them, the
    /// suffix is random.
    /// </summary>
    Rename,

    /// <summary>Replace the existing file.</summary>
    Overwrite,

    /// <summary>Keep the existing file and do not write the new one.</summary>
    Skip,

    /// <summary>Keep the existing file and report an error.</summary>
    Fail,
}

/// <summary>
/// Permissions for new files and folders on Linux. Windows ignores these: new files there take the
/// folder's access control list. The process umask can only remove permissions from these, never add them.
/// </summary>
public sealed class FilePermissions
{
    /// <summary>Owner read/write, group read (0640): patient data is not readable by other local accounts.</summary>
    public static FilePermissions Default => new();

    /// <summary>Use the operating system's defaults (typically 0644 files, 0755 folders: readable by everyone).</summary>
    public static FilePermissions OperatingSystemDefault => new() { FileMode = null, DirectoryMode = null };

    /// <summary>Mode for new files. Default 0640. Null uses the OS default.</summary>
    public UnixFileMode? FileMode { get; set; } = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;

    /// <summary>Mode for new folders. Default 0750. Null uses the OS default. Existing folders are not changed.</summary>
    public UnixFileMode? DirectoryMode { get; set; } =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
}

/// <summary>
/// Writes files so a reader never sees a half-written file: content goes to <c>name.hl7.xxxx.tmp</c>
/// in the target folder, is flushed to disk, then renamed to the final name.
/// </summary>
internal static class SafeFile
{
    /// <summary>The end of the name of a quarantine report.</summary>
    public const string ReportExtension = ".errors.txt";

    /// <summary>After this many numbered names, a random one: counting further gets slower each time, and has to end somewhere.</summary>
    private const int MaxNumberedNames = 100;

    /// <summary>Writes a file safely. Returns the final path, or null when skipped because the file exists.</summary>
    public static async Task<string?> WriteAsync(string path, OverwritePolicy policy, ReadOnlyMemory<byte> content, CancellationToken ct,
        FilePermissions? permissions = null)
    {
        string fullPath = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(fullPath)!;
        CreateDirectory(dir, permissions);

        if (policy == OverwritePolicy.Skip && File.Exists(fullPath)) return null;
        if (policy == OverwritePolicy.Fail && File.Exists(fullPath)) throw AlreadyExists(fullPath);

        string temp = TempPathFor(fullPath);
        string? written = null;
        try
        {
            var fs = CreateNew(temp, permissions, bufferSize: 0);
            await using (fs.ConfigureAwait(false))
            {
                await WriteAsync(fs, content, ct).ConfigureAwait(false);
                FlushToDisk(fs, content.Length);
            }
            return written = CommitTemp(temp, fullPath, policy);
        }
        finally
        {
            if (written is null) TryDelete(temp);
        }
    }

    /// <summary>Writes to a file that has no buffer: a small piece on this thread, see <see cref="Sources.SafeRead.SmallFile"/>.</summary>
    public static ValueTask WriteAsync(FileStream file, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        if (content.Length > Sources.SafeRead.SmallFile) return file.WriteAsync(content, ct);
        ct.ThrowIfCancellationRequested();
        file.Write(content.Span);
        return ValueTask.CompletedTask;
    }

    /// <summary>Makes what was written to a file survive a power cut.</summary>
    public static void FlushToDisk(FileStream file, long length)
    {
        // A large file takes long on any disk, and small ones should not wait for it.
        if (length > Sources.SafeRead.SmallFile) Flush();
        else FlushTurns.Flush(file.Name, Flush);

        bool Flush()
        {
            file.Flush(flushToDisk: true);
            return true;
        }
    }

    /// <summary>Renames a finished temp file to its final name, applying the overwrite policy, so that a power cut does not undo it.</summary>
    public static string? CommitTemp(string temp, string finalPath, OverwritePolicy policy)
    {
        string? written = Rename(temp, finalPath, policy);
        // Whoever is told that the file is written may delete the source, or mark a database row as processed.
        if (written is not null) NativeFiles.FlushFolder(Path.GetDirectoryName(written)!);
        return written;
    }

    private static string? Rename(string temp, string finalPath, OverwritePolicy policy)
    {
        switch (policy)
        {
            case OverwritePolicy.Overwrite:
                Move(temp, finalPath, overwrite: true);
                return finalPath;

            case OverwritePolicy.Skip:
                return TryMoveNoReplace(temp, finalPath) ? finalPath : null;

            case OverwritePolicy.Fail:
                return TryMoveNoReplace(temp, finalPath) ? finalPath : throw AlreadyExists(finalPath);

            default:
                string dir = Path.GetDirectoryName(finalPath)!;
                // The clean-up finds quarantine reports by their whole ending, so the suffix goes before it.
                string ext = finalPath.EndsWith(ReportExtension, StringComparison.OrdinalIgnoreCase) ? ReportExtension : Path.GetExtension(finalPath);
                string name = Path.GetFileName(finalPath)[..^ext.Length];
                for (int i = 0; i < MaxNumberedNames + 3; i++)
                {
                    string suffix = i == 0 ? string.Empty : i < MaxNumberedNames ? $"_{i}" : $"_{Guid.NewGuid().ToString("N")[..12]}";
                    string candidate = Path.Combine(dir, name + suffix + ext);
                    if (TryMoveNoReplace(temp, candidate)) return candidate;
                }
                throw new IOException($"Could not find a free file name for '{Path.GetFileName(finalPath)}'.");
        }
    }

    /// <summary>Creates a folder (and missing parents); on Linux new folders get the configured mode.</summary>
    public static void CreateDirectory(string dir, FilePermissions? permissions)
    {
        if (permissions?.DirectoryMode is { } mode && !OperatingSystem.IsWindows())
        {
            // .NET applies the mode to the last folder only, so create each missing parent with it too.
            var missing = new Stack<string>();
            for (string? d = Path.GetFullPath(dir); d is not null && !Directory.Exists(d); d = Path.GetDirectoryName(d)) missing.Push(d);
            foreach (string d in missing) Directory.CreateDirectory(d, mode);
        }
        else
        {
            Directory.CreateDirectory(dir);
        }
    }

    /// <summary>Creates a file that must not exist yet, for this writer only; on Linux it gets the configured mode.</summary>
    public static FileStream CreateNew(string path, FilePermissions? permissions, int bufferSize = 64 * 1024, FileAccess access = FileAccess.Write)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = access,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
            BufferSize = bufferSize,
        };
        if (permissions?.FileMode is { } mode && !OperatingSystem.IsWindows())
            options.UnixCreateMode = mode;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return new FileStream(path, options);
            }
            catch (IOException ex) when (OperatingSystem.IsLinux() && ex.HResult == NativeFiles.InUse && attempt < 10)
            {
                // Linux creates the file first and locks it after that. Another program, such as one that watches the folder,
                // opened our empty file in between.
                File.Delete(path);
            }
        }
    }

    /// <summary>
    /// The final name and a random ending. A name near the limit of 255 characters (bytes on Linux) is shortened to make room,
    /// but keeps its extension: the clean-up goes by that.
    /// </summary>
    public static string TempPathFor(string finalPath)
    {
        const int longest = 240;
        string name = Path.GetFileName(finalPath), ext = Path.GetExtension(name);
        if (System.Text.Encoding.UTF8.GetByteCount(name) > longest)
        {
            int left = longest - System.Text.Encoding.UTF8.GetByteCount(ext);
            name = left > 0 ? FileNamingStrategy.Truncate(name[..^ext.Length], left, left) + ext : FileNamingStrategy.Truncate(name, longest, longest);
        }
        return Path.Join(Path.GetDirectoryName(finalPath), $"{name}.{Guid.NewGuid().ToString("N")[..8]}.tmp");
    }

    /// <summary>Renames without replacing. Returns false if the target already exists.</summary>
    private static bool TryMoveNoReplace(string source, string target)
    {
        // On Linux the rename itself tells at once. On Windows it does so with an exception, which takes longer than looking first.
        if (!OperatingSystem.IsLinux() && File.Exists(target)) return false;
        try
        {
            return Move(source, target, overwrite: false);
        }
        catch (IOException) when (File.Exists(target))
        {
            return false; // another writer created it first
        }
    }

    /// <summary>Renames a temp file. Returns false if the target already exists.</summary>
    private static bool Move(string temp, string target, bool overwrite) => Confirm(temp, target, () =>
    {
        // .NET's rename is safe on Windows, but on Linux it could replace a file that another writer has just created.
        if (!overwrite && OperatingSystem.IsLinux() && NativeFiles.TryRenameNoReplace(temp, target) is { } renamed) return renamed;
        WhenFree(() => File.Move(temp, target, overwrite), temp, target);
        return true;
    });

    /// <summary>
    /// Windows does not rename, replace or delete a file while another program has it open. Virus scanners, backups and the
    /// search index open new files for a moment, so this waits for up to about a second before it gives up.
    /// </summary>
    public static void WhenFree(Action action, params string[] files)
    {
        int denied = 0;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < 7 && IsInUse(ex))
            {
                Thread.Sleep(10 << attempt);
            }
        }

        bool IsInUse(Exception ex) => ex.HResult switch
        {
            unchecked((int)0x80070020) => true, // sharing violation
            // Access denied: a file to be replaced is open, or was a moment ago. If not, waiting does not help: this account has no right to replace it.
            unchecked((int)0x80070005) => Array.Exists(files, NativeFiles.IsHeldOpen) || ++denied < 3,
            _ => false,
        };
    }

    /// <summary>
    /// Checks whether a rename that seems to have failed was done after all: on a network share the answer can get lost.
    /// Trying again would then fail, or deliver the message twice.
    /// </summary>
    internal static bool Confirm(string temp, string target, Func<bool> rename)
    {
        var file = new FileInfo(temp);
        var (exists, length, written) = file.Exists ? (true, file.Length, file.LastWriteTimeUtc) : default;
        var identity = NativeFiles.IdentityOf(temp);
        try
        {
            return rename() || IsDone();
        }
        catch (IOException) when (IsDone())
        {
            return true;
        }

        // The target could also be an older file, but a rename keeps the size, and the date or the file's number. (On an SMB share,
        // Linux gives a new file a date of its own, and the server's date later.)
        bool IsDone() => exists && IsGone(temp) && new FileInfo(target) is { Exists: true } now && now.Length == length
            && (now.LastWriteTimeUtc == written || (identity is not null && identity == NativeFiles.IdentityOf(target, askServer: true)));
    }

    /// <summary>Deletes a file. An error does not count when the file is gone: on a network share only the answer can get lost.</summary>
    public static void Delete(string path, Action delete)
    {
        try
        {
            delete();
        }
        catch (IOException) when (IsGone(path))
        {
            // It is deleted.
        }
    }

    /// <summary>True only when there is certainly no such file: File.Exists also says no when a network share does not answer.</summary>
    public static bool IsGone(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return false;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            WhenFree(() => File.Delete(path), path); // does nothing when there is no such file
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static IOException AlreadyExists(string path) =>
        new($"The file '{Path.GetFileName(path)}' already exists in '{Path.GetDirectoryName(path)}'.");
}
