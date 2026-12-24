using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Hl7Lib.Output;
using Hl7Lib.Sources;

namespace Hl7Lib.Audit;

public enum Hl7AuditEventType
{
    /// <summary>A pipeline run started.</summary>
    RunStarted,

    /// <summary>A pipeline run finished (or stopped early).</summary>
    RunCompleted,

    /// <summary>One message finished processing, whatever its outcome (succeeded, invalid, quarantined, failed...).</summary>
    MessageProcessed,

    /// <summary>A file was sent (or failed to send) to one destination.</summary>
    FileTransferred,

    /// <summary>A source file was deleted after a Move transfer reached every destination.</summary>
    SourceFileDeleted,

    /// <summary>The retention clean-up deleted (or failed to delete) a file.</summary>
    RetentionDelete,
}

/// <summary>
/// One audit record: who did what, to which file or message, when, and with what outcome.
/// It never contains field values from messages. Identifiers that are recorded:
/// <list type="bullet">
/// <item><see cref="SourceId"/> and <see cref="SourcePath"/>: the input file, or the database key.</item>
/// <item><see cref="ControlId"/>: MSH-10, the message control ID.</item>
/// <item><see cref="File"/> and <see cref="Destination"/>: file and folder paths.</item>
/// </list>
/// If your input files are named after patients, those names will appear in <see cref="SourceId"/>.
/// </summary>
public sealed record Hl7AuditEvent
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public required Hl7AuditEventType Type { get; init; }

    /// <summary>Links every event of one pipeline or transfer run.</summary>
    public string? RunId { get; init; }

    /// <summary>The computer the event happened on.</summary>
    public string Host { get; init; } = Environment.MachineName;

    /// <summary>The account the process ran as.</summary>
    public string Account { get; init; } = OperatingSystem.IsWindows() && Environment.UserDomainName is { Length: > 0 } d
        ? $@"{d}\{Environment.UserName}"
        : NativeFiles.LinuxAccount();

    /// <summary>For example Succeeded, Invalid, Quarantined, Failed, Skipped, Deleted.</summary>
    public string? Outcome { get; init; }

    public string? SourceId { get; init; }

    /// <summary>The path of the input file, when the message came from one.</summary>
    public string? SourcePath { get; init; }
    public string? ControlId { get; init; }
    public string? MessageType { get; init; }

    /// <summary>The processing stage where a message finished or failed.</summary>
    public string? Stage { get; init; }

    /// <summary>The file written, sent, quarantined or deleted.</summary>
    public string? File { get; init; }

    /// <summary>The destination folder, or the file created there.</summary>
    public string? Destination { get; init; }

    public string? Sha256 { get; init; }

    /// <summary>Validation rule codes, e.g. REQUIRED, SEGMENT_ORDER. Never field values.</summary>
    public IReadOnlyList<string>? IssueCodes { get; init; }

    /// <summary>Extra detail, such as an error description. Never field values.</summary>
    public string? Detail { get; init; }

    /// <summary>Counts for run summaries, e.g. Succeeded=500.</summary>
    public IReadOnlyDictionary<string, long>? Counts { get; init; }

    /// <summary>The event as one line of JSON (fields that are not set are left out).</summary>
    public string ToJson() => Encoding.UTF8.GetString(ToUtf8Json().WrittenSpan);

    internal ArrayBufferWriter<byte> ToUtf8Json()
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("timestamp", Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)); // e.g. 2026-12-17T10:15:02.1234567Z
            w.WriteString("type", Type.ToString());
            Write(w, "runId", RunId);
            Write(w, "host", Host);
            Write(w, "account", Account);
            Write(w, "outcome", Outcome);
            Write(w, "sourceId", SourceId);
            Write(w, "sourcePath", SourcePath);
            Write(w, "controlId", ControlId);
            Write(w, "messageType", MessageType);
            Write(w, "stage", Stage);
            Write(w, "file", File);
            Write(w, "destination", Destination);
            Write(w, "sha256", Sha256);
            if (IssueCodes is { Count: > 0 })
            {
                w.WriteStartArray("issueCodes");
                foreach (string c in IssueCodes) w.WriteStringValue(c);
                w.WriteEndArray();
            }
            Write(w, "detail", Detail);
            if (Counts is { Count: > 0 })
            {
                w.WriteStartObject("counts");
                foreach (var (k, v) in Counts) w.WriteNumber(k, v);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        return buffer;
    }

    private static void Write(Utf8JsonWriter w, string name, string? value)
    {
        if (value is not null) w.WriteString(name, value);
    }

    public override string ToString() => ToJson();
}

/// <summary>Receives audit events. Implementations must be thread-safe: events arrive from parallel workers.</summary>
public interface IHl7AuditSink
{
    void Write(Hl7AuditEvent auditEvent);
}

/// <summary>
/// Sends each event to your own code, e.g. to Microsoft.Extensions.Logging:
/// <code>new CallbackAuditSink(e => logger.LogInformation("{Audit}", e.ToJson()))</code>
/// The callback must be thread-safe.
/// </summary>
public sealed class CallbackAuditSink(Action<Hl7AuditEvent> callback) : IHl7AuditSink
{
    private readonly Action<Hl7AuditEvent> _callback = callback ?? throw new ArgumentNullException(nameof(callback));

    public void Write(Hl7AuditEvent auditEvent) => _callback(auditEvent);
}

/// <summary>
/// Appends events as JSON Lines (one JSON object per line) to <c>audit-yyyyMMdd.jsonl</c> files in a folder,
/// one file per UTC day. Only one writer can use a file: when several processes or sinks share the folder, the others
/// write <c>audit-yyyyMMdd_2.jsonl</c>, <c>_3</c>... (as does an account that may not write to the first account's file), so read <c>audit-*.jsonl</c> to get everything. Lines are only ever appended, and each is flushed to the operating system before
/// <see cref="Write"/> returns. On Linux new files are 0640 by default. Thread-safe.
/// </summary>
/// <remarks>
/// For tamper resistance, give the audit folder to a separate account that the processing service can only
/// append to (or ship the lines to a central log store) so the service cannot rewrite its own history.
/// </remarks>
public sealed class JsonLinesAuditSink : IHl7AuditSink, IDisposable
{
    private const int MaxWriters = 100;

    private readonly string _directory;
    private readonly FilePermissions _permissions;
    private readonly Lock _lock = new();
    private FileStream? _stream;
    private string _path = string.Empty;
    private NativeFiles.FileStatus? _identity; // of the open file; it stays the same while the file is open
    private DateOnly _day;
    private bool _lineCutShort;
    private bool _disposed;

    public JsonLinesAuditSink(string directory, FilePermissions? permissions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _permissions = permissions ?? FilePermissions.Default;
    }

    public string Directory => _directory;

    public void Write(Hl7AuditEvent auditEvent)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        var line = auditEvent.ToUtf8Json();
        line.Write("\n"u8);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var stream = StreamFor(DateOnly.FromDateTime(auditEvent.Timestamp.UtcDateTime));
            try
            {
                if (_lineCutShort)
                {
                    // Keep a failed write from spoiling the next line too: part of it may be in the file.
                    stream.Seek(0, SeekOrigin.End);
                    stream.WriteByte((byte)'\n');
                }
                stream.Write(line.WrittenSpan);
                stream.Flush();
                _lineCutShort = false;
            }
            catch (IOException)
            {
                _lineCutShort = true;
                throw;
            }
        }
    }

    private FileStream StreamFor(DateOnly day)
    {
        if (_stream is not null && day == _day && !IsChangedByOthers(_stream)) return _stream;
        _stream?.Dispose();
        _stream = null;
        _lineCutShort = false;
        SafeFile.CreateDirectory(_directory, _permissions);
        var options = new FileStreamOptions
        {
            Mode = FileMode.Append,
            Access = FileAccess.Write,
            BufferSize = 0, // a line that does not fit on a full disk must not be kept and written later
            // Others may read the log while it is written, but never write to it: two writers would overwrite each other's
            // lines. On Linux the lock is advisory, so tail, log shippers and so on can still read the file.
            Share = FileShare.Read, // Linux: see OpenForThisWriterOnly
        };
        if (_permissions.FileMode is { } mode && !OperatingSystem.IsWindows()) options.UnixCreateMode = mode;
        string date = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture); // some cultures count years differently
        for (int n = 1, missing = 0; ; n++)
        {
            string path = Path.Combine(_directory, n == 1 ? $"audit-{date}.jsonl" : $"audit-{date}_{n}.jsonl");
            try
            {
                // A crash or power cut can leave half a line: do not add to it.
                (_stream, bool cutShort) = OpenForThisWriterOnly(path, options);
                (_path, _day, _lineCutShort) = (path, day, cutShort);
                _identity = NativeFiles.IdentityOf(_stream.SafeFileHandle);
                return _stream;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && n < MaxWriters && (Path.Exists(path) || ++missing < 5))
            {
                // Another writer has this file, or it belongs to another account: try the next one. If there is no such file,
                // log rotation has just moved it, or no file can be made here at all.
            }
        }
    }

    /// <summary>
    /// True when the log was moved, deleted or emptied, as log rotation does. Linux allows that while the file is open: further
    /// lines would go to a file that nobody can find, or end up after a gap filled with zeros.
    /// </summary>
    private bool IsChangedByOthers(FileStream stream)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            return NativeFiles.IsNoLongerAt(_path, _identity) || (!_lineCutShort && stream.Length != stream.Position);
        }
        catch (IOException)
        {
            return false; // it cannot be told; the event may still be written
        }
    }

    /// <summary>
    /// Opens a log so that no second writer can use it. On Linux this takes the lock itself: .NET ignores a failed lock on a
    /// mounted SMB share, and a lock that .NET already holds cannot be checked there. Also says if the last line is cut short.
    /// </summary>
    private static (FileStream Stream, bool CutShort) OpenForThisWriterOnly(string path, FileStreamOptions options)
    {
        if (!OperatingSystem.IsLinux())
        {
            bool cutShort = EndsMidLine(path);
            return (new FileStream(path, options), cutShort);
        }
        var stream = OpenToShare(path, options);
        try
        {
            return (stream, LockAndGoToEnd(stream));
        }
        catch (Exception ex)
        {
            stream.Dispose();
            if (ex is not (DllNotFoundException or EntryPointNotFoundException)) throw;
            bool cutShort = EndsMidLine(path);
            // No C library to call: .NET's own lock is better than none.
            return (new FileStream(path, With(options, FileMode.Append, FileAccess.Write, FileShare.None)), cutShort);
        }
    }

    /// <summary>Linux only: locks an open log and gets ready to add to it. Returns true if its last line is cut short.</summary>
    internal static bool LockAndGoToEnd(FileStream stream)
    {
        if (NativeFiles.IsLockedByAnother(stream.SafeFileHandle, exclusive: true)) throw new IOException("Another writer has this file.");
        // Only now is the end of the file certain: until the lock was taken, another writer could still add lines, and
        // writing where the file ended when it was opened would overwrite them.
        long end = stream.Seek(0, SeekOrigin.End);
        Span<byte> last = stackalloc byte[1];
        return stream.CanRead && end > 0 && RandomAccess.Read(stream.SafeFileHandle, last, end - 1) == 1 && last[0] != '\n';
    }

    /// <summary>Opens a log without locking others out, with read access too (to check its last line) if the account has it.</summary>
    internal static FileStream OpenToShare(string path, FileStreamOptions options)
    {
        try
        {
            return new FileStream(path, With(options, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite));
        }
        catch (UnauthorizedAccessException)
        {
            return new FileStream(path, With(options, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
        }
    }

    private static FileStreamOptions With(FileStreamOptions options, FileMode mode, FileAccess access, FileShare share)
    {
        var copy = new FileStreamOptions { Mode = mode, Access = access, Share = share, BufferSize = options.BufferSize };
        if (!OperatingSystem.IsWindows()) copy.UnixCreateMode = options.UnixCreateMode;
        return copy;
    }

    private static bool EndsMidLine(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (file.Length == 0) return false;
            file.Seek(-1, SeekOrigin.End);
            return file.ReadByte() != '\n';
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // append-only rights: it cannot be checked
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _stream?.Dispose();
            _stream = null;
        }
    }
}

/// <summary>Writes to a sink without letting a failing sink break processing; counts failures instead.</summary>
internal sealed class AuditWriter(IHl7AuditSink? sink, string runId)
{
    private long _failures;

    public string RunId { get; } = runId;

    public bool Enabled => sink is not null;

    public long Failures => Interlocked.Read(ref _failures);

    /// <summary>Returns false if the event could not be written.</summary>
    public bool Write(Hl7AuditEvent auditEvent)
    {
        if (sink is null) return true;
        try
        {
            sink.Write(auditEvent.RunId is null ? auditEvent with { RunId = RunId } : auditEvent);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Interlocked.Increment(ref _failures);
            return false;
        }
    }

    public static string NewRunId() => Guid.NewGuid().ToString("N");
}
