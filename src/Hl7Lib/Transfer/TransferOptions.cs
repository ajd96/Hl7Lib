using Hl7Lib.Output;

namespace Hl7Lib.Transfer;

public enum TransferMode
{
    /// <summary>Leave the source file in place.</summary>
    Copy,

    /// <summary>
    /// Delete the source file once every destination has received it. The source is kept if any destination failed or
    /// skipped it, or if the file changed during the copy.
    /// </summary>
    Move,
}

public enum TransferStatus
{
    Succeeded,
    Skipped,
    Failed,
}

/// <summary>How files are copied or moved to their destinations.</summary>
public sealed class TransferOptions
{
    public TransferMode Mode { get; set; } = TransferMode.Copy;

    /// <summary>
    /// Used by <see cref="Hl7Lib.Processing.Hl7Pipeline"/>: where finished files are delivered.
    /// Strings convert automatically, e.g. <c>Destinations = { @"\\server\share\inbound", "/mnt/archive" }</c>.
    /// </summary>
    public List<TransferDestination> Destinations { get; } = [];

    /// <summary>Default: <see cref="OverwritePolicy.Fail"/>, so a file already in the destination is reported, not replaced.</summary>
    public OverwritePolicy OverwritePolicy { get; set; } = OverwritePolicy.Fail;

    /// <summary>Re-read each copy and compare its SHA-256 hash with the source. Default: true.</summary>
    public bool VerifyChecksum { get; set; } = true;

    /// <summary>Extra attempts after a transient I/O error, such as a brief network drop. Default: 3.</summary>
    public int RetryCount { get; set; } = 3;

    /// <summary>The wait before the first retry; it doubles on each later retry, up to 1 minute. Default: 1 second.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The most files copied at the same time, so a network share is not flooded. Default: 4.</summary>
    public int MaxConcurrentTransfers { get; set; } = 4;

    /// <summary>
    /// Keep the source file's last-modified time on the copy. Default false: copies are dated when they arrive. Leave it
    /// off for folders cleaned by <see cref="Hl7Lib.Retention.Hl7RetentionCleaner"/>, which goes by that date: a copy that
    /// kept an old date could be deleted as soon as it arrived.
    /// </summary>
    public bool PreserveTimestamps { get; set; }

    /// <summary>
    /// Linux permissions for copied files and new destination folders. Default: 0640 files, 0750 folders.
    /// On Windows (including shares), copies take the destination folder's access control list.
    /// </summary>
    public FilePermissions Permissions { get; set; } = FilePermissions.Default;

    /// <summary>
    /// Follow symbolic links and junctions when sending a folder. Default false: links are skipped, so a link
    /// planted in the source folder cannot make the service copy files from elsewhere.
    /// </summary>
    public bool FollowSymbolicLinks { get; set; }

    /// <summary>
    /// When sending a folder, leave files that changed more recently than this for the next transfer. Default: none are left.
    /// A file that is still open for writing is always refused on Windows and, where Linux can tell, on Linux. It cannot tell on
    /// network shares, for files of another account, or when the sender closes the file between writes: set this there, above
    /// all with <see cref="TransferMode.Move"/>, unless senders write under another name and rename.
    /// </summary>
    public TimeSpan MinFileAge { get; set; }

    /// <summary>
    /// Records one audit event per file and destination, and one when a moved source file is deleted.
    /// Inside <see cref="Hl7Lib.Processing.Hl7Pipeline"/>, <see cref="Hl7Lib.Processing.Hl7ProcessingOptions.Audit"/> is used instead.
    /// </summary>
    public Hl7Lib.Audit.IHl7AuditSink? Audit { get; set; }

    /// <summary>The longest wait that doubling leads to.</summary>
    private static readonly TimeSpan MaxGrownDelay = TimeSpan.FromMinutes(1);

    internal TimeSpan DelayAfter(int attempts)
    {
        double grown = RetryDelay.TotalSeconds * Math.Pow(2, Math.Min(attempts - 1, 30));
        return grown <= MaxGrownDelay.TotalSeconds ? TimeSpan.FromSeconds(grown) : RetryDelay > MaxGrownDelay ? RetryDelay : MaxGrownDelay;
    }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(RetryCount);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConcurrentTransfers, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(RetryDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(MinFileAge, TimeSpan.Zero);
    }
}

/// <summary>
/// A folder files are delivered to: a local folder (<c>C:\Out</c>, <c>/var/hl7/out</c>), a Windows share
/// (<c>\\server\share\hl7</c>) or a network drive mounted on Linux (<c>/mnt/hl7</c>).
/// </summary>
/// <param name="Path">The destination folder. It is created if it does not exist.</param>
/// <param name="Credential">
/// Windows only: the account used to connect to the share in <paramref name="Path"/>. Leave null to use the
/// account the application runs as (recommended). On Linux, mount the share first instead.
/// </param>
public sealed record TransferDestination(string Path, NetworkShareCredential? Credential = null)
{
    public static implicit operator TransferDestination(string path) => new(path);

    public static TransferDestination FromString(string path) => new(path);

    public override string ToString() => Path;
}

/// <summary>The outcome of sending one file to one destination.</summary>
public sealed record TransferResult(
    string SourceFile,
    string Destination,
    TransferStatus Status,
    string? DestinationFile = null,
    int Attempts = 0,
    string? Error = null,
    string? Sha256 = null)
{
    public bool Succeeded => Status == TransferStatus.Succeeded;

    /// <summary>The length and date of the source file that was copied. Null if the destination doesn't say.</summary>
    internal (long Length, DateTime Date)? Copied { get; init; }

    /// <summary>On one line, whatever characters are in the file names.</summary>
    public override string ToString() => Sources.Hl7SourceItem.OneLine(
        $"TransferResult {{ SourceFile = {SourceFile}, Destination = {Destination}, Status = {Status}, DestinationFile = {DestinationFile}, Attempts = {Attempts}, Error = {Error}, Sha256 = {Sha256} }}")!;
}

/// <summary>The outcome of a transfer run.</summary>
public sealed class TransferReport
{
    public TransferReport(IReadOnlyList<TransferResult> results, TimeSpan elapsed)
        : this(results, elapsed, string.Empty, 0)
    {
    }

    internal TransferReport(IReadOnlyList<TransferResult> results, TimeSpan elapsed, string runId, long auditFailures)
    {
        RunId = runId;
        AuditFailures = auditFailures;
        Results = results;
        Elapsed = elapsed;
    }

    public IReadOnlyList<TransferResult> Results { get; }

    /// <summary>Identifies this transfer run in the audit trail.</summary>
    public string RunId { get; }

    /// <summary>How many audit events could not be written.</summary>
    public long AuditFailures { get; }
    public TimeSpan Elapsed { get; }
    public int SucceededCount => Results.Count(r => r.Status == TransferStatus.Succeeded);
    public int SkippedCount => Results.Count(r => r.Status == TransferStatus.Skipped);
    public int FailedCount => Results.Count(r => r.Status == TransferStatus.Failed);

    /// <summary>True when every file reached every destination. A skipped file did not.</summary>
    public bool AllSucceeded => Results.All(r => r.Succeeded);

    public override string ToString() =>
        $"{Results.Count} transfers: {SucceededCount} succeeded, {SkippedCount} skipped, {FailedCount} failed in {Elapsed.TotalSeconds:F1}s";
}
