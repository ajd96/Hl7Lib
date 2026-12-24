using System.Globalization;
using System.IO.Enumeration;
using System.Text.RegularExpressions;
using Hl7Lib.Audit;
using Hl7Lib.Output;

namespace Hl7Lib.Retention;

/// <summary>Settings for <see cref="Hl7RetentionCleaner"/>.</summary>
public sealed class RetentionOptions
{
    /// <summary>The folder to clean, e.g. an output, archive or quarantine folder. Required.</summary>
    public string? Directory { get; set; }

    /// <summary>
    /// Files older than this (by last-modified time) are deleted. Required; at least one hour. Files copied with
    /// <c>TransferOptions.PreserveTimestamps</c> keep their original date, so they count as that old when they arrive.
    /// </summary>
    public TimeSpan MaxAge { get; set; }

    /// <summary>File name patterns to delete. Default: <c>*.hl7</c> and quarantine reports <c>*.errors.txt</c>.</summary>
    public List<string> Patterns { get; } = ["*.hl7", "*.errors.txt"];

    /// <summary>Also clean sub-folders. Default false.</summary>
    public bool Recursive { get; set; }

    /// <summary>Report what would be deleted without deleting anything. Default false.</summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// Also delete this library's temporary files (<c>name.hl7.1a2b3c4d.tmp</c>) for matching names that were left
    /// behind by a crash or power cut and are older than <see cref="TempFileMaxAge"/>. Default true.
    /// </summary>
    public bool DeleteAbandonedTempFiles { get; set; } = true;

    /// <summary>The age after which a temporary file counts as abandoned. Default: 1 day.</summary>
    public TimeSpan TempFileMaxAge { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Delete sub-folders left empty by the clean-up (never <see cref="Directory"/> itself). Default false.</summary>
    public bool DeleteEmptyFolders { get; set; }

    /// <summary>Records each deletion (and failure) with its path, age and size. No file contents are read.</summary>
    public IHl7AuditSink? Audit { get; set; }

    /// <summary>The clock, replaceable for tests. Default: the system clock.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Directory);
        if (MaxAge < TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(MaxAge), MaxAge, "MaxAge must be at least one hour, so a mistake cannot delete files that are still being processed.");
        ArgumentOutOfRangeException.ThrowIfLessThan(TempFileMaxAge, TimeSpan.FromHours(1));
        if (Patterns.Count == 0) throw new ArgumentException("At least one file name pattern is required.", nameof(Patterns));
        foreach (string p in Patterns)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(p);
            if (p.Count(char.IsLetterOrDigit) < 2)
                throw new ArgumentException($"The pattern '{p}' would match almost any file. Use specific patterns such as *.hl7: the clean-up must only delete files it is meant to.", nameof(Patterns));
            if (p.Contains('/', StringComparison.Ordinal) || p.Contains('\\', StringComparison.Ordinal))
                throw new ArgumentException("Patterns are file names, not paths.", nameof(Patterns));
        }
        ArgumentNullException.ThrowIfNull(TimeProvider);
    }
}

/// <summary>One file the clean-up deleted, would delete (dry run), or failed to delete, or a sub-folder it could not read.</summary>
public sealed record RetentionItem(string Path, DateTime LastWriteTimeUtc, long Length, string? Error = null)
{
    public bool Failed => Error is not null;

    /// <summary>On one line, whatever characters are in the file name.</summary>
    public override string ToString() => Sources.Hl7SourceItem.OneLine(string.Create(CultureInfo.InvariantCulture,
        $"RetentionItem {{ Path = {Path}, LastWriteTimeUtc = {LastWriteTimeUtc:O}, Length = {Length}, Error = {Error} }}"))!;
}

/// <summary>The outcome of a clean-up.</summary>
public sealed class RetentionReport
{
    internal RetentionReport(IReadOnlyList<RetentionItem> items, bool dryRun, string runId, long auditFailures)
    {
        Items = items;
        DryRun = dryRun;
        RunId = runId;
        AuditFailures = auditFailures;
    }

    /// <summary>Every file deleted (or, in a dry run, that would be deleted), and every failure.</summary>
    public IReadOnlyList<RetentionItem> Items { get; }

    public bool DryRun { get; }
    public string RunId { get; }
    public long AuditFailures { get; }

    public IEnumerable<RetentionItem> Deleted => Items.Where(i => !i.Failed);
    public IEnumerable<RetentionItem> Failures => Items.Where(i => i.Failed);
    public int DeletedCount => Deleted.Count();
    public int FailedCount => Failures.Count();
    public long BytesDeleted => Deleted.Sum(i => i.Length);

    public override string ToString() =>
        $"{(DryRun ? "Would delete" : "Deleted")} {DeletedCount} file(s), {BytesDeleted:N0} bytes; {FailedCount} failed.";
}

/// <summary>
/// Deletes HL7 files older than a set age from a folder, so patient data is not kept longer than your
/// retention policy allows. Run it on a schedule (Windows Task Scheduler, cron, a hosted service).
/// </summary>
/// <remarks>
/// Safety: only files matching <see cref="RetentionOptions.Patterns"/> are deleted; symbolic links, junctions,
/// hidden and system files are skipped and never followed; a drive or filesystem root is refused; and
/// <see cref="RetentionOptions.MaxAge"/> must be at least an hour. Try <see cref="RetentionOptions.DryRun"/> first.
/// Deletion is an ordinary file delete: on disks without encryption the data may be recoverable, so keep
/// patient data on encrypted volumes.
/// </remarks>
public sealed class Hl7RetentionCleaner
{
    private readonly RetentionOptions _options;

    public Hl7RetentionCleaner(RetentionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        _options = options;
    }

    private static Regex TempSuffix() => Sources.FolderFiles.TempSuffix();

    /// <summary>Deletes the expired files and returns what was done.</summary>
    public RetentionReport Run(CancellationToken cancellationToken = default)
    {
        string root = Path.GetFullPath(_options.Directory!);
        if (string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(Path.GetPathRoot(root) ?? string.Empty),
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Refusing to clean a filesystem root ('{root}'). Point Directory at the HL7 folder itself.");
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Folder not found: {_options.Directory}");

        var audit = new AuditWriter(_options.Audit, AuditWriter.NewRunId());
        DateTime now = _options.TimeProvider.GetUtcNow().UtcDateTime;
        DateTime cutoff = Before(now, _options.MaxAge);
        DateTime tempCutoff = Before(now, _options.TempFileMaxAge);
        var items = new List<RetentionItem>();
        var touchedFolders = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (file, listingError) in Sources.FolderFiles.List(root, "*", _options.Recursive, followSymbolicLinks: false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (listingError is not null)
            {
                // Expired files may be in there, so it must not look as if all is well.
                items.Add(new RetentionItem(file, default, 0, listingError));
                audit.Write(new Hl7AuditEvent { Type = Hl7AuditEventType.RetentionDelete, Outcome = "Failed", File = file, Detail = listingError });
                continue;
            }
            var info = new FileInfo(file);

            DateTime limit;
            if (Matches(info.Name)) limit = cutoff;
            else if (_options.DeleteAbandonedTempFiles && TempSuffix().IsMatch(info.Name) && Matches(TempSuffix().Replace(info.Name, string.Empty)))
                limit = tempCutoff;
            else continue;

            DateTime written = default;
            long length = 0;
            string? error = null;
            try
            {
                if (Sources.FolderFiles.HasUnreadableName(file)) error = Sources.FolderFiles.UnreadableName;
                else if (NativeFiles.IsLink(file, info.Attributes)) continue;
                else (written, length) = (info.LastWriteTimeUtc, info.Length);
                if (written > now && written - now > TimeSpan.FromDays(1)) error = "The file is dated in the future, so its age is not known."; // it may have expired
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue; // deleted while we looked: nothing to do
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = $"The age of the file could not be read: {ex.GetType().Name}."; // it may have expired
            }
            if (written >= limit && error is null) continue;

            if (error is null && !_options.DryRun)
            {
                try
                {
                    NativeFiles.DeleteBeneath(root, file);
                    touchedFolders.Add(info.DirectoryName!);
                }
                catch (FileNotFoundException)
                {
                    continue; // another clean-up was first
                }
                catch (IOException) when (SafeFile.IsGone(file))
                {
                    touchedFolders.Add(info.DirectoryName!); // deleted: only the answer of a network share was lost
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    error = ex.Message;
                }
            }

            var item = new RetentionItem(file, written, length, error);
            items.Add(item);
            audit.Write(new Hl7AuditEvent
            {
                Type = Hl7AuditEventType.RetentionDelete,
                Outcome = error is not null ? "Failed" : _options.DryRun ? "DryRun" : "Deleted",
                File = file,
                Detail = error is null
                    ? $"lastWriteUtc={written:O}; ageDays={(now - written).TotalDays.ToString("F1", CultureInfo.InvariantCulture)}"
                    : error,
                Counts = new Dictionary<string, long> { ["bytes"] = length },
            });
        }

        if (_options.DeleteEmptyFolders && !_options.DryRun)
            DeleteEmptyFolders(root, touchedFolders);

        return new RetentionReport(items, _options.DryRun, audit.RunId, audit.Failures);
    }

    /// <summary>An age longer than the calendar means never.</summary>
    private static DateTime Before(DateTime now, TimeSpan age) => age < now - DateTime.MinValue ? now - age : DateTime.MinValue;

    private bool Matches(string name) =>
        _options.Patterns.Exists(p => FileSystemName.MatchesSimpleExpression(p.Trim(), name, ignoreCase: true));

    private static void DeleteEmptyFolders(string root, HashSet<string> folders)
    {
        // Deepest first, walking up to (but never including) the root.
        foreach (string start in folders.OrderByDescending(f => f.Length))
        {
            string? dir = start;
            while (dir is not null && dir.Length > root.Length && dir.StartsWith(root, StringComparison.Ordinal))
            {
                try
                {
                    var info = new DirectoryInfo(dir);
                    if (info.LinkTarget is not null || info.EnumerateFileSystemInfos().Any()) break;
                    NativeFiles.DeleteBeneath(root, dir, folder: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    break;
                }
                dir = Path.GetDirectoryName(dir);
            }
        }
    }
}
