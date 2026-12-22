using System.Runtime.CompilerServices;
using System.Text;

namespace Hl7Lib.Sources;

/// <summary>
/// One message read from a source. Either <see cref="RawText"/> (to be parsed by the pipeline)
/// or an already-parsed <see cref="Message"/> is set.
/// </summary>
/// <param name="Id">An identifier for results and file naming, e.g. a file name, database key or <c>memory#3</c>.</param>
/// <param name="RawText">The message text, or null when <paramref name="Message"/> is supplied.</param>
/// <param name="Message">An already-parsed message. The pipeline modifies this instance in place.</param>
/// <param name="SourcePath">The file the message came from, when it came from a file.</param>
public sealed record Hl7SourceItem(string Id, string? RawText, Hl7Message? Message = null, string? SourcePath = null)
{
    /// <summary>
    /// Set when the item could not be read (too large, unreadable file...). The pipeline reports the item as
    /// invalid at the Parse stage and carries on with the rest.
    /// </summary>
    public string? ReadError { get; init; }
}

/// <summary>Somewhere messages come from: memory, a stream, a folder, a database...</summary>
public interface IHl7Source
{
    /// <summary>Reads messages one at a time, so large sources do not have to fit in memory.</summary>
    IAsyncEnumerable<Hl7SourceItem> ReadAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Factory methods for the built-in sources. Files and streams are decoded with the encoding you pass or, by default, the
/// character set each message declares in MSH-18 (UTF-8 if it has none). Input that does not fit is reported as a failed
/// item rather than read with replacement characters.
/// </summary>
public static class Hl7Source
{
    /// <summary>
    /// The largest file or stream read by default: 100 MB. Larger inputs are reported as errors rather than read,
    /// so one huge or hostile file cannot exhaust memory. Messages with large embedded documents may need more.
    /// </summary>
    public const long DefaultMaxInputBytes = 100L * 1024 * 1024;

    /// <summary>A single string. If it holds several messages (or a batch file) each is returned separately.</summary>
    public static IHl7Source FromString(string text, string id = "memory") => FromStrings([text], id);

    /// <summary>Message strings held in memory. A string holding several messages is split.</summary>
    public static IHl7Source FromStrings(IEnumerable<string> messages, string idPrefix = "memory") =>
        new DelegateSource(ct => ReadStrings(messages.ToAsyncEnumerable(), idPrefix, ct));

    /// <summary>Message strings produced asynchronously (e.g. from a queue or an API).</summary>
    public static IHl7Source FromAsyncStrings(IAsyncEnumerable<string> messages, string idPrefix = "memory") =>
        new DelegateSource(ct => ReadStrings(messages, idPrefix, ct));

    /// <summary>Already-parsed messages. They are modified in place by the pipeline.</summary>
    public static IHl7Source FromMessages(IEnumerable<Hl7Message> messages, string idPrefix = "memory") =>
        new DelegateSource(ct => ReadMessages(messages, idPrefix, ct));

    /// <summary>A stream of HL7 text holding one or more messages. The stream is read to the end but not closed.</summary>
    public static IHl7Source FromStream(Stream stream, string id = "stream", Encoding? encoding = null, long maxBytes = DefaultMaxInputBytes) =>
        new DelegateSource(ct => ReadStream(stream, id, encoding, maxBytes, ct));

    /// <summary>A single file holding one or more messages.</summary>
    public static IHl7Source FromFile(string path, Encoding? encoding = null, long maxBytes = DefaultMaxInputBytes) =>
        new DelegateSource(ct => ReadFile(path, null, encoding, maxBytes, ct));

    /// <summary>
    /// Every matching file in a folder (and optionally its sub-folders), in name order.
    /// Files are read one at a time, so large folders do not fill memory. Hidden and system files are skipped, and
    /// so are symbolic links and junctions unless <paramref name="followSymbolicLinks"/> is true (a link planted in
    /// the folder could otherwise make the service read files from anywhere it has access to). Files that cannot be
    /// read, or are larger than <paramref name="maxFileBytes"/>, are reported as failed items; the run carries on.
    /// </summary>
    public static IHl7Source FromFolder(string directory, string searchPattern = "*.hl7", bool recursive = false, Encoding? encoding = null,
        bool followSymbolicLinks = false, long maxFileBytes = DefaultMaxInputBytes) =>
        new DelegateSource(ct => ReadFolder(directory, searchPattern, recursive, encoding, followSymbolicLinks, maxFileBytes, ct));

    /// <summary>Folder enumeration settings shared by folder sources and folder transfers.</summary>
    internal static EnumerationOptions FolderEnumeration(bool recursive, bool followSymbolicLinks) => new()
    {
        RecurseSubdirectories = recursive,
        MatchCasing = MatchCasing.CaseInsensitive, // same behaviour on Windows, macOS and Linux
        IgnoreInaccessible = true,                 // an unreadable sub-folder is skipped rather than ending the run
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | (followSymbolicLinks ? 0 : FileAttributes.ReparsePoint),
    };

    /// <summary>Several sources one after another.</summary>
    public static IHl7Source Combine(params IHl7Source[] sources) =>
        new DelegateSource(ct => ReadCombined(sources, ct));

    private static async IAsyncEnumerable<Hl7SourceItem> ReadStrings(IAsyncEnumerable<string> messages, string prefix,
        [EnumeratorCancellation] CancellationToken ct)
    {
        int n = 0;
        await foreach (string text in messages.WithCancellation(ct).ConfigureAwait(false))
        {
            foreach (var item in SplitText(text, () => $"{prefix}#{++n}", sourcePath: null))
                yield return item;
        }
    }

    private static async IAsyncEnumerable<Hl7SourceItem> ReadMessages(IEnumerable<Hl7Message> messages, string prefix,
        [EnumeratorCancellation] CancellationToken ct)
    {
        int n = 0;
        foreach (var m in messages)
        {
            ct.ThrowIfCancellationRequested();
            yield return new Hl7SourceItem($"{prefix}#{++n}", null, m);
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async IAsyncEnumerable<Hl7SourceItem> ReadStream(Stream stream, string id, Encoding? encoding, long maxBytes,
        [EnumeratorCancellation] CancellationToken ct)
    {
        string? text = null, error = null;
        byte[]? bytes = await SafeRead.ReadBoundedAsync(stream, maxBytes, ct).ConfigureAwait(false);
        if (bytes is null) error = $"The stream is larger than the {maxBytes:N0}-byte limit.";
        else (text, error) = TryDecode(bytes, encoding);
        if (text is null)
        {
            yield return new Hl7SourceItem(id, null) { ReadError = error };
            yield break;
        }
        int n = 0;
        foreach (var item in SplitText(text, () => $"{id}#{++n}", sourcePath: null))
            yield return item;
    }

    private static async IAsyncEnumerable<Hl7SourceItem> ReadFile(string path, string? root, Encoding? encoding, long maxBytes,
        [EnumeratorCancellation] CancellationToken ct)
    {
        string name = Path.GetFileName(path);
        string? text = null;
        string? error = null;
        try
        {
            var stream = SafeRead.Open(path, root);
            await using (stream.ConfigureAwait(false))
            {
                byte[]? bytes = stream.Length > maxBytes ? null : await SafeRead.ReadBoundedAsync(stream, maxBytes, ct).ConfigureAwait(false);
                if (bytes is null) error = $"The file is larger than the {maxBytes:N0}-byte limit.";
                else (text, error) = TryDecode(bytes, encoding);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"The file could not be read: {ex.GetType().Name}.";
        }
        if (error is not null)
        {
            yield return new Hl7SourceItem(name, null, SourcePath: path) { ReadError = error };
            yield break;
        }

        var parts = SplitOrRaw(text!);
        int n = 0;
        foreach (string part in parts)
        {
            // A one-message file keeps the file name as its ID; multi-message files get name#1, name#2...
            string itemId = parts.Count == 1 ? name : $"{name}#{++n}";
            yield return new Hl7SourceItem(itemId, part, SourcePath: path);
        }
    }

    private static async IAsyncEnumerable<Hl7SourceItem> ReadFolder(string directory, string pattern, bool recursive, Encoding? encoding,
        bool followSymbolicLinks, long maxFileBytes, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Input folder not found: {directory}");

        var files = Directory.EnumerateFiles(directory, pattern, FolderEnumeration(recursive, followSymbolicLinks))
            .Order(StringComparer.OrdinalIgnoreCase);

        foreach (string file in files)
        {
            ct.ThrowIfCancellationRequested();
            await foreach (var item in ReadFile(file, followSymbolicLinks ? null : directory, encoding, maxFileBytes, ct).ConfigureAwait(false))
                yield return item;
        }
    }

    private static async IAsyncEnumerable<Hl7SourceItem> ReadCombined(IHl7Source[] sources, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var source in sources)
        {
            await foreach (var item in source.ReadAsync(ct).ConfigureAwait(false))
                yield return item;
        }
    }

    /// <summary>Decodes a file's bytes; the error text never quotes the content.</summary>
    private static (string? Text, string? Error) TryDecode(byte[] bytes, Encoding? encoding)
    {
        try
        {
            return (Hl7Charset.Decode(bytes, encoding), null);
        }
        catch (Hl7ParseException ex)
        {
            return (null, ex.Message);
        }
    }

    private static IEnumerable<Hl7SourceItem> SplitText(string text, Func<string> nextId, string? sourcePath) =>
        SplitOrRaw(text).Select(part => new Hl7SourceItem(nextId(), part, SourcePath: sourcePath));

    /// <summary>
    /// Splits text into messages. If the text cannot be split (it is malformed), it is returned whole so
    /// the pipeline reports it as a failed message rather than stopping the run.
    /// </summary>
    internal static List<string> SplitOrRaw(string text)
    {
        try
        {
            var parts = Hl7BatchSplitter.Split(text).ToList();
            return parts.Count == 0 ? [text] : parts;
        }
        catch (Hl7ParseException)
        {
            return [text];
        }
    }

    private sealed class DelegateSource(Func<CancellationToken, IAsyncEnumerable<Hl7SourceItem>> read) : IHl7Source
    {
        public IAsyncEnumerable<Hl7SourceItem> ReadAsync(CancellationToken cancellationToken = default) => read(cancellationToken);
    }
}
