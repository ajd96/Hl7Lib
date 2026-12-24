using System.Runtime.CompilerServices;
using System.Text;
using Hl7Lib.Processing;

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

    /// <summary>A Linux file name can hold line breaks, which must not add false lines to a log or report.</summary>
    internal static string? OneLine(string? text) => text is null ? null
        : string.Concat(text.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? '_' : c));

    /// <summary>For logs: leaves out the message, which holds patient data.</summary>
    public override string ToString() => OneLine($"Hl7SourceItem {{ Id = {Id}, SourcePath = {SourcePath}, ReadError = {ReadError} }}")!;
}

/// <summary>Somewhere messages come from: memory, a stream, a folder, a database...</summary>
public interface IHl7Source
{
    /// <summary>Reads messages one at a time, so large sources do not have to fit in memory.</summary>
    IAsyncEnumerable<Hl7SourceItem> ReadAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Factory methods for the built-in sources. Files and streams are decoded with the encoding you pass or, by default, the
/// character set each message declares in MSH-18 (UTF-8 if it has none). A message that does not fit is reported as a failed
/// item rather than read with replacement characters; the other messages in the same file are still read.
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
    /// Files are read a few at a time (one for each worker of the pipeline, and large ones one by one), so large folders do not
    /// fill memory. Hidden and system files are skipped, and
    /// so are symbolic links and junctions unless <paramref name="followSymbolicLinks"/> is true (a link planted in
    /// the folder could otherwise make the service read files from anywhere it has access to). Files that cannot be
    /// read, or are larger than <paramref name="maxFileBytes"/>, are reported as failed items, and so are sub-folders that
    /// cannot be read; the run carries on. This library's own unfinished <c>.tmp</c> files are skipped.
    /// </summary>
    /// <param name="directory">The folder. The run fails if it does not exist or cannot be read.</param>
    /// <param name="searchPattern">For example <c>*.hl7</c>.</param>
    /// <param name="recursive">Read sub-folders too.</param>
    /// <param name="encoding">Default null: the character set each message declares.</param>
    /// <param name="followSymbolicLinks">See above.</param>
    /// <param name="maxFileBytes">The largest file read.</param>
    /// <param name="minFileAge">
    /// Leave files that changed more recently than this for the next run. A file that is still open for writing is always
    /// refused on Windows and, where Linux can tell, on Linux. It cannot tell on network shares, for files of another account,
    /// or when the sender closes the file between writes: use this there, unless senders write under another name and rename.
    /// The date comes from the file server, so allow for clocks that differ.
    /// </param>
    public static IHl7Source FromFolder(string directory, string searchPattern = "*.hl7", bool recursive = false, Encoding? encoding = null,
        bool followSymbolicLinks = false, long maxFileBytes = DefaultMaxInputBytes, TimeSpan minFileAge = default) =>
        new DelegateSource((readers, ct) => ReadFolder(directory, searchPattern, recursive, encoding, followSymbolicLinks, maxFileBytes, minFileAge, readers, ct));

    /// <summary>Several sources one after another.</summary>
    public static IHl7Source Combine(params IHl7Source[] sources) =>
        new DelegateSource((readers, ct) => ReadCombined(sources, readers, ct));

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
        if (await SafeRead.ReadBoundedAsync(stream, maxBytes, ct).ConfigureAwait(false) is not { } bytes)
        {
            yield return new Hl7SourceItem(id, null) { ReadError = $"The stream is larger than the {maxBytes:N0}-byte limit." };
            yield break;
        }
        var parts = DecodeAndSplit(bytes.Span, encoding);
        int n = 0;
        foreach (var part in parts)
        {
            string itemId = part.Error is not null && parts.Count == 1 ? id : $"{id}#{++n}";
            yield return new Hl7SourceItem(itemId, part.Text) { ReadError = part.Error };
        }
    }

    private static async IAsyncEnumerable<Hl7SourceItem> ReadFile(string path, string? root, Encoding? encoding, long maxBytes,
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var item in ItemsOf(path, await LoadFileAsync(path, root, encoding, maxBytes, Task.CompletedTask, ct).ConfigureAwait(false)))
            yield return item;
    }

    /// <summary>
    /// Reads a file and splits it into messages. A file that cannot be read gives one error. One that is not small is only read
    /// once <paramref name="turn"/> has completed, so that several of them together do not fill memory.
    /// </summary>
    private static async Task<List<MessageText>> LoadFileAsync(string path, string? root, Encoding? encoding, long maxBytes,
        Task turn, CancellationToken ct)
    {
        try
        {
            var stream = SafeRead.Open(path, root);
            await using (stream.ConfigureAwait(false))
            {
                if (stream.Length > SafeRead.SmallFile) await turn.WaitAsync(ct).ConfigureAwait(false);
                var read = stream.Length > maxBytes ? null : await SafeRead.ReadBoundedAsync(stream, maxBytes, ct).ConfigureAwait(false);
                return read is { } bytes ? DecodeAndSplit(bytes.Span, encoding) : [new($"The file is larger than the {maxBytes:N0}-byte limit.")];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [new($"The file could not be read: {ex.GetType().Name}.")];
        }
    }

    private static IEnumerable<Hl7SourceItem> ItemsOf(string path, List<MessageText> parts)
    {
        string name = Path.GetFileName(path);
        int n = 0;
        foreach (var part in parts)
        {
            // A one-message file keeps the file name as its ID; multi-message files get name#1, name#2...
            string itemId = parts.Count == 1 ? name : $"{name}#{++n}";
            yield return new Hl7SourceItem(itemId, part.Text, SourcePath: path) { ReadError = part.Error };
        }
    }

    /// <summary>
    /// Reads up to <paramref name="readers"/> files at the same time. On a network share most of the time is spent waiting for
    /// an answer, so reading them one after another would keep every worker waiting.
    /// </summary>
    private static async IAsyncEnumerable<Hl7SourceItem> ReadFolder(string directory, string pattern, bool recursive, Encoding? encoding,
        bool followSymbolicLinks, long maxFileBytes, TimeSpan minFileAge, int readers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Input folder not found: {directory}");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ahead = new Queue<(string File, Task<List<MessageText>> Parts, TaskCompletionSource Turn)>();
        try
        {
            foreach (var (file, error) in FolderFiles.List(directory, pattern, recursive, followSymbolicLinks).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                if (error is null && FolderFiles.TempSuffix().IsMatch(file)) continue;
                var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ahead.Enqueue((file, error is not null ? Task.FromResult<List<MessageText>>([new(error)])
                    : readers == 1 ? LoadAsync(file, Task.CompletedTask)
                    : BlockingThreads.StartAsync(readers, () => LoadAsync(file, turn.Task)), turn));
                if (ahead.Count < readers) continue;
                foreach (var item in await NextAsync().ConfigureAwait(false)) yield return item;
            }
            while (ahead.Count > 0)
            {
                foreach (var item in await NextAsync().ConfigureAwait(false)) yield return item;
            }
        }
        finally
        {
            // Stopped early: files that were read ahead are left for the next run. None may still be open after this.
            await stop.CancelAsync().ConfigureAwait(false);
            foreach (var (_, parts, _) in ahead) await ((Task)parts).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task<List<MessageText>> LoadAsync(string file, Task turn) =>
            FolderFiles.IsTooNew(file, minFileAge) ? []
                : await LoadFileAsync(file, followSymbolicLinks ? null : directory, encoding, maxFileBytes, turn, stop.Token).ConfigureAwait(false);

        async Task<IEnumerable<Hl7SourceItem>> NextAsync()
        {
            var (file, parts, turn) = ahead.Peek();
            turn.TrySetResult();
            var items = ItemsOf(file, await parts.ConfigureAwait(false));
            ahead.Dequeue();
            return items;
        }
    }

    private static async IAsyncEnumerable<Hl7SourceItem> ReadCombined(IHl7Source[] sources, int readers, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var source in sources)
        {
            await foreach (var item in ReadAsync(source, readers, ct).ConfigureAwait(false))
                yield return item;
        }
    }

    /// <summary>Reads a source for a pipeline with several workers: a folder is then read with as many readers.</summary>
    internal static IAsyncEnumerable<Hl7SourceItem> ReadAsync(IHl7Source source, int readers, CancellationToken ct) =>
        source is DelegateSource own ? own.ReadAsync(readers, ct) : source.ReadAsync(ct);

    /// <summary>
    /// The messages in a file's bytes, in order, with an error in place of each message whose bytes do not fit its character
    /// set; the others are still read. The error text never quotes the content.
    /// </summary>
    private static List<MessageText> DecodeAndSplit(ReadOnlySpan<byte> bytes, Encoding? encoding)
    {
        var pieces = Hl7Charset.DecodePieces(bytes, encoding);
        var parts = new List<MessageText>();
        foreach (var (text, error) in pieces)
        {
            // Around a bad message there can be text with only batch segments in it, which is not a message.
            if (text is null) parts.Add(new(error!));
            else if (pieces.Count == 1 || !HoldsNoMessages(text)) parts.AddRange(SplitOrRaw(text));
        }
        if (Hl7BatchSplitter.TotalsProblem(pieces.ConvertAll(p => p.Text)) is { } problem) parts.Add(new(problem));
        return parts;
    }

    /// <summary>True when there are only batch segments. An empty batch that is <paramref name="complete"/> has its trailer too.</summary>
    private static bool HoldsNoMessages(string text, bool complete = false)
    {
        string? last = null;
        foreach (var line in new Hl7Parser.LineEnumerator(text))
        {
            last = Hl7Parser.BoundaryName(line);
            if (last is null or "MSH") return false;
        }
        return !complete || last is "BTS" or "FTS";
    }

    private static IEnumerable<Hl7SourceItem> SplitText(string text, Func<string> nextId, string? sourcePath) =>
        SplitOrRaw(text).Select(part => new Hl7SourceItem(nextId(), part.Text, SourcePath: sourcePath))
            .Concat(Hl7BatchSplitter.TotalsProblem([text]) is { } problem
                ? [new Hl7SourceItem(nextId(), null, SourcePath: sourcePath) { ReadError = problem }] : []);

    /// <summary>
    /// Splits text into messages. Segments that belong to no message become an item of their own, and text with too many
    /// messages is returned whole, so the pipeline reports a failed message rather than stopping the run. A batch that was sent
    /// without messages gives nothing.
    /// </summary>
    private static List<MessageText> SplitOrRaw(string text)
    {
        try
        {
            var parts = Hl7BatchSplitter.Split(text, keepStrayText: true);
            return parts.Count == 0 && !HoldsNoMessages(text, complete: true) ? [new(text.AsMemory())] : parts.ConvertAll(part => new MessageText(part));
        }
        catch (Hl7ParseException)
        {
            return [new(text.AsMemory())];
        }
    }

    /// <summary>
    /// A message as a part of the text it came in, or why there is none. Copied from that text only when it is its turn, so that
    /// a large batch file does not take up memory twice.
    /// </summary>
    private readonly struct MessageText
    {
        private readonly ReadOnlyMemory<char> _text;

        public MessageText(ReadOnlyMemory<char> text) => _text = text;

        public MessageText(string error) => Error = error;

        public string? Error { get; }

        public string? Text => Error is null ? _text.ToString() : null;
    }

    private sealed class DelegateSource(Func<int, CancellationToken, IAsyncEnumerable<Hl7SourceItem>> read) : IHl7Source
    {
        public DelegateSource(Func<CancellationToken, IAsyncEnumerable<Hl7SourceItem>> read) : this((_, ct) => read(ct))
        {
        }

        public IAsyncEnumerable<Hl7SourceItem> ReadAsync(CancellationToken cancellationToken = default) => read(1, cancellationToken);

        public IAsyncEnumerable<Hl7SourceItem> ReadAsync(int readers, CancellationToken cancellationToken) => read(readers, cancellationToken);
    }
}
