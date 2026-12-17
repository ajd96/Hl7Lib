namespace Hl7Lib.Output;

/// <summary>What to do when the target file already exists.</summary>
public enum OverwritePolicy
{
    /// <summary>Keep the existing file and add a suffix to the new one: <c>name_1.hl7</c>, <c>name_2.hl7</c>...</summary>
    Rename,

    /// <summary>Replace the existing file.</summary>
    Overwrite,

    /// <summary>Keep the existing file and do not write the new one.</summary>
    Skip,

    /// <summary>Keep the existing file and report an error.</summary>
    Fail,
}

/// <summary>
/// Writes files so a reader never sees a half-written file: content goes to <c>name.hl7.xxxx.tmp</c>
/// in the target folder, is flushed to disk, then renamed to the final name.
/// </summary>
internal static class SafeFile
{
    private const int MaxRenameAttempts = 10_000;

    /// <summary>Writes a file safely. Returns the final path, or null when skipped because the file exists.</summary>
    public static async Task<string?> WriteAsync(string path, OverwritePolicy policy,
        Func<Stream, CancellationToken, Task> write, CancellationToken ct)
    {
        string fullPath = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(dir);

        if (policy == OverwritePolicy.Skip && File.Exists(fullPath)) return null;
        if (policy == OverwritePolicy.Fail && File.Exists(fullPath)) throw AlreadyExists(fullPath);

        string temp = TempPathFor(fullPath);
        try
        {
            var fs = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                BufferSize = 64 * 1024,
            });
            await using (fs.ConfigureAwait(false))
            {
                await write(fs, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }
            return CommitTemp(temp, fullPath, policy);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>Renames a finished temp file to its final name, applying the overwrite policy.</summary>
    public static string? CommitTemp(string temp, string finalPath, OverwritePolicy policy)
    {
        switch (policy)
        {
            case OverwritePolicy.Overwrite:
                File.Move(temp, finalPath, overwrite: true);
                return finalPath;

            case OverwritePolicy.Skip:
                return TryMoveNoReplace(temp, finalPath) ? finalPath : null;

            case OverwritePolicy.Fail:
                return TryMoveNoReplace(temp, finalPath) ? finalPath : throw AlreadyExists(finalPath);

            default:
                string dir = Path.GetDirectoryName(finalPath)!;
                string name = Path.GetFileNameWithoutExtension(finalPath);
                string ext = Path.GetExtension(finalPath);
                for (int i = 0; i < MaxRenameAttempts; i++)
                {
                    string candidate = i == 0 ? finalPath : Path.Combine(dir, $"{name}_{i}{ext}");
                    if (TryMoveNoReplace(temp, candidate)) return candidate;
                }
                throw new IOException($"Could not find a free file name for '{Path.GetFileName(finalPath)}'.");
        }
    }

    public static string TempPathFor(string finalPath) =>
        $"{finalPath}.{Guid.NewGuid():N}"[..(finalPath.Length + 9)] + ".tmp";

    /// <summary>Renames without replacing. Returns false if the target already exists.</summary>
    private static bool TryMoveNoReplace(string source, string target)
    {
        if (File.Exists(target)) return false;
        try
        {
            File.Move(source, target, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(target))
        {
            return false; // another writer created it first
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static IOException AlreadyExists(string path) =>
        new($"The file '{Path.GetFileName(path)}' already exists in '{Path.GetDirectoryName(path)}'.");
}
