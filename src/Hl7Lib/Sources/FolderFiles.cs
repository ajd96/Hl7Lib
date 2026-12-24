using System.IO.Enumeration;
using System.Text.RegularExpressions;
using Hl7Lib.Output;

namespace Hl7Lib.Sources;

/// <summary>Lists the files in a folder for sources, transfers and the retention clean-up.</summary>
internal static partial class FolderFiles
{
    /// <summary>The end of the names this library gives files it has not finished writing.</summary>
    [GeneratedRegex(@"\.[0-9a-f]{8}\.tmp\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex TempSuffix();

    /// <summary>
    /// The matching files, or, for a sub-folder that cannot be listed, its path and the reason: files in it would otherwise be
    /// missed without anyone knowing. Hidden and system files are skipped, and so are links unless they are to be followed.
    /// </summary>
    /// <exception cref="IOException">The folder itself cannot be listed.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder itself cannot be listed.</exception>
    public static IEnumerable<(string Path, string? Error)> List(string root, string pattern, bool recursive, bool followSymbolicLinks)
    {
        if (Path.IsPathRooted(pattern)) throw new ArgumentException("The search pattern cannot be a full path.", nameof(pattern));
        // As in .NET, a pattern can start with a sub-folder (in\*.hl7): the search, also of the folders below it, starts there.
        string subFolder = Path.GetDirectoryName(pattern) ?? string.Empty;
        if (subFolder.Length > 0) (root, pattern) = (Path.Join(root, subFolder), Path.GetFileName(pattern));

        var folders = new Stack<string>([root]);
        // Links can lead back to a folder above them, or several to one folder: read each folder once.
        var seen = followSymbolicLinks ? new HashSet<string>(StringComparer.Ordinal) : null;
        while (folders.TryPop(out string? folder))
        {
            if (seen is not null && !seen.Add(RealPath(folder))) continue;
            List<(string Path, bool IsFolder)> entries = [];
            string? error = null;
            try
            {
                // Linux lists an entry of an NTFS disk again, many times over, when the folder changes meanwhile.
                entries = [.. Entries(folder, pattern, recursive, followSymbolicLinks).DistinctBy(e => e.Path, StringComparer.Ordinal)];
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
            foreach (var (path, isFolder) in entries)
            {
                if (isFolder) folders.Push(path);
                else yield return (path, null);
            }
        }
    }

    /// <summary>
    /// The files that match and, when asked for, every folder: listed together, because on a network share each listing takes
    /// several requests. <see cref="Directory.EnumerateFiles(string, string, EnumerationOptions)"/> cannot tell a link on Windows
    /// from a file on a volume with Data Deduplication.
    /// </summary>
    private static FileSystemEnumerable<(string Path, bool IsFolder)> Entries(string folder, string pattern, bool withFolders, bool followSymbolicLinks)
    {
        bool skipLinks = !followSymbolicLinks;
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            // On Linux this needs no further question to the file system for each file.
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | (skipLinks && OperatingSystem.IsLinux() ? FileAttributes.ReparsePoint : 0),
        };
        return new(folder, (ref entry) => (entry.ToSpecifiedFullPath(), entry.IsDirectory), options)
        {
            // Upper and lower case are the same on Linux too.
            ShouldIncludePredicate = (ref entry) =>
                (entry.IsDirectory ? withFolders : FileSystemName.MatchesSimpleExpression(pattern, entry.FileName, ignoreCase: true))
                && !(skipLinks && OperatingSystem.IsWindows() && NativeFiles.IsLink(entry.ToFullPath(), entry.Attributes)),
        };
    }

    /// <summary>Why a file or folder with such a name cannot be used.</summary>
    public const string UnreadableName = "The name is not valid UTF-8, so .NET cannot open it.";

    /// <summary>
    /// True for a Linux name that .NET could not read: it shows the bytes that do not fit as U+FFFD, and that name does not
    /// exist. It must not be mistaken for a file that has been removed since it was listed.
    /// </summary>
    public static bool HasUnreadableName(string path) => path.Contains('\uFFFD', StringComparison.Ordinal) && !Path.Exists(path);

    /// <summary>The path with every link in it followed, or the path itself when that is not possible.</summary>
    public static string RealPath(string folder)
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
