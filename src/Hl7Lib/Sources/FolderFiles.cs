using System.Text.RegularExpressions;

namespace Hl7Lib.Sources;

/// <summary>Lists the files in a folder for sources, transfers and the retention clean-up.</summary>
internal static partial class FolderFiles
{
    /// <summary>The end of the names this library gives files it has not finished writing.</summary>
    [GeneratedRegex(@"\.[0-9a-f]{8}\.tmp$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex TempSuffix();

    /// <summary>
    /// The matching files, or, for a sub-folder that cannot be listed, its path and the reason: files in it would otherwise be
    /// missed without anyone knowing. Hidden and system files are skipped, and so are links unless they are to be followed.
    /// </summary>
    /// <exception cref="IOException">The folder itself cannot be listed.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder itself cannot be listed.</exception>
    public static IEnumerable<(string Path, string? Error)> List(string root, string pattern, bool recursive, bool followSymbolicLinks)
    {
        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive, // same behaviour on Windows and Linux
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | (followSymbolicLinks ? 0 : FileAttributes.ReparsePoint),
        };
        var folders = new Stack<string>([root]);
        // Links can lead back to a folder above them, or several to one folder: read each folder once.
        var seen = followSymbolicLinks ? new HashSet<string>(StringComparer.Ordinal) : null;
        while (folders.TryPop(out string? folder))
        {
            if (seen is not null && !seen.Add(RealPath(folder))) continue;
            List<string> files = [], subFolders = [];
            string? error = null;
            try
            {
                files = [.. Directory.EnumerateFiles(folder, pattern, options)];
                if (recursive) subFolders = [.. Directory.EnumerateDirectories(folder, "*", options)];
            }
            catch (DirectoryNotFoundException) when (folder != root && HasUnreadableName(folder))
            {
                error = UnreadableName;
            }
            catch (DirectoryNotFoundException) when (folder != root)
            {
                // Removed since its parent was listed.
            }
            catch (Exception ex) when (folder != root && ex is IOException or UnauthorizedAccessException)
            {
                error = $"The folder could not be read: {ex.GetType().Name}.";
            }
            if (error is not null) yield return (folder, error);
            foreach (string file in files) yield return (file, null);
            foreach (string sub in subFolders) folders.Push(sub);
        }
    }

    /// <summary>Why a file or folder with such a name cannot be used.</summary>
    public const string UnreadableName = "The name is not valid UTF-8, so .NET cannot open it.";

    /// <summary>
    /// True for a Linux name that .NET could not read: it shows the bytes that do not fit as U+FFFD, and that name does not
    /// exist. It must not be mistaken for a file that has been removed since it was listed.
    /// </summary>
    public static bool HasUnreadableName(string path) => path.Contains('\uFFFD', StringComparison.Ordinal) && !Path.Exists(path);

    /// <summary>The path with every link in it followed, or the path itself when that is not possible.</summary>
    private static string RealPath(string folder)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        try
        {
            for (int links = 0; links < 40; links++)
            {
                string? link = path;
                while (link is not null && Directory.ResolveLinkTarget(link, returnFinalTarget: false) is null) link = Path.GetDirectoryName(link);
                if (link is null) return path;
                string target = Path.TrimEndingDirectorySeparator(Directory.ResolveLinkTarget(link, returnFinalTarget: false)!.FullName);
                path = path.Length == link.Length ? target : Path.Join(target, path[link.Length..]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Listing the folder reports it if it matters.
        }
        return path;
    }

    /// <summary>
    /// True when a file changed so recently that it may still be being written. A date far in the future is a wrong clock,
    /// not a new file: such a file would otherwise never be read.
    /// </summary>
    public static bool IsTooNew(string path, TimeSpan minAge)
    {
        if (minAge <= TimeSpan.Zero) return false;
        try
        {
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(path);
            return age < minAge && age > TimeSpan.FromDays(-1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // reading it will fail too, and that is reported
        }
    }
}
