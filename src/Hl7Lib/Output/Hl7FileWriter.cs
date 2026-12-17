using System.Globalization;

namespace Hl7Lib.Output;

/// <summary>Writes messages to <c>.hl7</c> files.</summary>
public static class Hl7FileWriter
{
    /// <summary>
    /// Writes one message to a file. Returns the path written (which differs from <paramref name="path"/> when
    /// <see cref="OverwritePolicy.Rename"/> added a suffix), or null when skipped because the file exists.
    /// </summary>
    public static Task<string?> WriteAsync(Hl7Message message, string path, Hl7FileWriteOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        options ??= new();
        byte[] bytes = options.TextEncoding.GetBytes(message.ToString(options.SegmentTerminator));
        return SafeFile.WriteAsync(path, options.OverwritePolicy,
            (s, ct) => s.WriteAsync(bytes, ct).AsTask(), cancellationToken);
    }

    /// <summary>
    /// Writes several messages to one file, optionally wrapped in FHS/BHS ... BTS/FTS batch segments.
    /// </summary>
    public static async Task<string?> WriteManyAsync(IEnumerable<Hl7Message> messages, string path,
        Hl7FileWriteOptions? options = null, BatchEnvelopeOptions? envelope = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        options ??= new();
        string full = Path.GetFullPath(path);
        await using var writer = new BatchFileWriter(full, options, envelope);
        await writer.StartAsync(cancellationToken).ConfigureAwait(false);
        foreach (var m in messages)
            await writer.AppendAsync(m.ToString(options.SegmentTerminator), cancellationToken).ConfigureAwait(false);
        return await writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Reads <c>.hl7</c> files.</summary>
public static class Hl7FileReader
{
    /// <summary>Reads every message in a file (one message, several, or a batch file).</summary>
    public static async Task<IReadOnlyList<Hl7Message>> ReadAsync(string path, System.Text.Encoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        string text = await File.ReadAllTextAsync(path, encoding ?? System.Text.Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        return Hl7Parser.ParseMany(text);
    }

    /// <summary>Reads a file holding exactly one message.</summary>
    public static async Task<Hl7Message> ReadSingleAsync(string path, System.Text.Encoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        string text = await File.ReadAllTextAsync(path, encoding ?? System.Text.Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        return Hl7Parser.Parse(text);
    }
}

/// <summary>
/// Streams messages into one file: writes to a temp file as messages arrive, adds the batch trailer
/// with the final count, then renames it into place.
/// </summary>
internal sealed class BatchFileWriter : IAsyncDisposable
{
    private readonly string _finalPath;
    private readonly string _tempPath;
    private readonly Hl7FileWriteOptions _options;
    private readonly BatchEnvelopeOptions? _envelope;
    private FileStream? _stream;
    private int _count;
    private bool _completed;

    public BatchFileWriter(string finalPath, Hl7FileWriteOptions options, BatchEnvelopeOptions? envelope)
    {
        _finalPath = finalPath;
        _tempPath = SafeFile.TempPathFor(finalPath);
        _options = options;
        _envelope = envelope;
    }

    public int Count => _count;

    public async Task StartAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_finalPath)!);
        if (_options.OverwritePolicy == OverwritePolicy.Fail && File.Exists(_finalPath))
            throw new IOException($"The file '{Path.GetFileName(_finalPath)}' already exists.");

        _stream = new FileStream(_tempPath, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
            BufferSize = 64 * 1024,
        });

        if (_envelope is not null)
        {
            var now = DateTimeOffset.Now;
            string ts = now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + now.ToString("zzz", CultureInfo.InvariantCulture).Replace(":", "", StringComparison.Ordinal);
            string controlId = _envelope.ControlId ?? now.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            await WriteTextAsync(Header("FHS", ts, controlId, Path.GetFileName(_finalPath)), ct).ConfigureAwait(false);
            await WriteTextAsync(Header("BHS", ts, controlId, null), ct).ConfigureAwait(false);
        }
    }

    public async Task AppendAsync(string messageText, CancellationToken ct)
    {
        if (_stream is null) throw new InvalidOperationException("StartAsync must be called first.");
        if (_count > 0 && _envelope is null && _options.MessageSeparator.Length > 0)
            await WriteTextAsync(_options.MessageSeparator, ct).ConfigureAwait(false);
        await WriteTextAsync(messageText, ct).ConfigureAwait(false);
        _count++;
    }

    /// <summary>Finishes the file and renames it into place. Returns the final path, or null if skipped.</summary>
    public async Task<string?> CompleteAsync(CancellationToken ct)
    {
        if (_stream is null) throw new InvalidOperationException("StartAsync must be called first.");
        if (_envelope is not null)
        {
            var enc = Hl7Encoding.Default;
            await WriteTextAsync($"BTS{enc.FieldSeparator}{_count}{_options.SegmentTerminator}", ct).ConfigureAwait(false);
            await WriteTextAsync($"FTS{enc.FieldSeparator}1{_options.SegmentTerminator}", ct).ConfigureAwait(false);
        }
        await _stream.FlushAsync(ct).ConfigureAwait(false);
        _stream.Flush(flushToDisk: true);
        await _stream.DisposeAsync().ConfigureAwait(false);
        _stream = null;
        _completed = true;
        return SafeFile.CommitTemp(_tempPath, _finalPath, _options.OverwritePolicy);
    }

    private string Header(string name, string timestamp, string controlId, string? fileName)
    {
        var e = _envelope!;
        var seg = Hl7Segment.Create(name, Hl7Encoding.Default);
        seg.SetValue(3, e.SendingApplication);
        seg.SetValue(4, e.SendingFacility);
        seg.SetValue(5, e.ReceivingApplication);
        seg.SetValue(6, e.ReceivingFacility);
        seg.SetValue(7, timestamp);
        if (fileName is not null) seg.SetValue(9, fileName);
        seg.SetValue(10, e.Comment);
        seg.SetValue(11, controlId);
        seg.TrimTrailingEmptyFields();
        return seg + _options.SegmentTerminator;
    }

    private async Task WriteTextAsync(string text, CancellationToken ct) =>
        await _stream!.WriteAsync(_options.TextEncoding.GetBytes(text), ct).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        if (_stream is not null) await _stream.DisposeAsync().ConfigureAwait(false);
        if (!_completed || File.Exists(_tempPath)) SafeFile.TryDelete(_tempPath);
    }
}
