using System.Globalization;
using System.Text;
using Hl7Lib.Sources;

namespace Hl7Lib.Output;

public enum OutputMode
{
    /// <summary>Write no files; processed messages are returned in the results.</summary>
    None,

    /// <summary>One <c>.hl7</c> file per message.</summary>
    FilePerMessage,

    /// <summary>All messages in one <c>.hl7</c> file, in input order.</summary>
    SingleFile,
}

/// <summary>Settings for writing <c>.hl7</c> files.</summary>
public sealed class Hl7FileWriteOptions
{
    /// <summary>
    /// Text encoding. Default null: the character set each message declares in MSH-18, or UTF-8 (no byte-order mark) if it
    /// has none. If you set one, make MSH-18 match it. A message with characters the encoding cannot represent fails; they
    /// are never replaced with <c>?</c>.
    /// </summary>
    public Encoding? TextEncoding { get; set; }

    /// <summary>Default: <see cref="OverwritePolicy.Rename"/>, so existing files are never replaced.</summary>
    public OverwritePolicy OverwritePolicy { get; set; } = OverwritePolicy.Rename;

    /// <summary>Segment terminator: line breaks. The HL7 standard uses a carriage return; some tools expect <c>"\r\n"</c>.</summary>
    /// <exception cref="ArgumentException">It is empty or has other characters: every segment would become part of the first.</exception>
    public string SegmentTerminator
    {
        get;
        set => field = !string.IsNullOrEmpty(value) && value.AsSpan().IndexOfAnyExcept('\r', '\n') < 0
            ? value : throw new ArgumentException("The segment terminator must be one or more line breaks.", nameof(value));
    } = Hl7Parser.SegmentTerminator;

    /// <summary>Text written between messages in a multi-message file without batch headers. Default: nothing.</summary>
    /// <exception cref="ArgumentException">It does not end in a line break: the next message would become part of the one before it.</exception>
    public string MessageSeparator
    {
        get;
        set => field = value is "" or [.., '\r' or '\n' or Hl7Parser.MllpStart]
            ? value : throw new ArgumentException("The message separator must end in a line break.", nameof(value));
    } = string.Empty;

    /// <summary>Linux permissions for new files and folders. Default: 0640 files, 0750 folders.</summary>
    public FilePermissions Permissions { get; set; } = FilePermissions.Default;

    internal Hl7FileWriteOptions WithOverwritePolicy(OverwritePolicy policy) => new()
    {
        TextEncoding = TextEncoding,
        OverwritePolicy = policy,
        SegmentTerminator = SegmentTerminator,
        MessageSeparator = MessageSeparator,
        Permissions = Permissions,
    };
}

/// <summary>Values for the FHS/BHS batch header segments. Unset values are left empty.</summary>
public sealed class BatchEnvelopeOptions
{
    public string? SendingApplication { get; set; }
    public string? SendingFacility { get; set; }
    public string? ReceivingApplication { get; set; }
    public string? ReceivingFacility { get; set; }

    /// <summary>FHS-11 / BHS-11. Default: a timestamp-based ID.</summary>
    public string? ControlId { get; set; }

    public string? Comment { get; set; }
}

/// <summary>Where and how the pipeline writes its output files.</summary>
public sealed class OutputOptions
{
    public OutputMode Mode { get; set; } = OutputMode.None;

    /// <summary>The folder files are written to. Required unless <see cref="Mode"/> is None.</summary>
    public string? Directory { get; set; }

    /// <summary>How per-message files are named. Default: by message control ID (MSH-10).</summary>
    public FileNamingStrategy FileNaming { get; set; } = FileNamingStrategy.ByControlId;

    public string FileExtension { get; set; } = ".hl7";

    /// <summary>
    /// The file name in <see cref="OutputMode.SingleFile"/> mode. Tokens: <c>{date}</c> (yyyyMMdd),
    /// <c>{time}</c> (HHmmss), <c>{timestamp}</c> (yyyyMMdd_HHmmss), all in local time.
    /// </summary>
    public string SingleFileName { get; set; } = "hl7_batch_{timestamp}.hl7";

    /// <summary>Wrap the single file in FHS/BHS ... BTS/FTS batch segments.</summary>
    public bool UseBatchEnvelope { get; set; }

    public BatchEnvelopeOptions BatchEnvelope { get; set; } = new();

    public Hl7FileWriteOptions File { get; set; } = new();

    internal string ResolveSingleFileName(DateTime now) =>
        FileNamingStrategy.Sanitize(SingleFileName
            .Replace("{timestamp}", now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{date}", now.ToString("yyyyMMdd", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{time}", now.ToString("HHmmss", CultureInfo.InvariantCulture), StringComparison.Ordinal));
}

/// <summary>
/// Decides the file name (without folder or extension) for each message. Names are cleaned so they are
/// valid on Windows and Linux.
/// </summary>
public sealed class FileNamingStrategy
{
    private readonly Func<Hl7Message, Hl7SourceItem, long, string> _name;

    private FileNamingStrategy(Func<Hl7Message, Hl7SourceItem, long, string> name) => _name = name;

    /// <summary>The message control ID (MSH-10); falls back to the source name if MSH-10 is empty.</summary>
    public static FileNamingStrategy ByControlId { get; } = new((m, item, i) =>
        m.ControlId is { Length: > 0 } id ? id : SourceName(item, i));

    /// <summary>The input file's name (or source ID, such as a database key), e.g. <c>adt_001</c>, or <c>batch_2</c> for the 2nd message of <c>batch.hl7</c>.</summary>
    public static FileNamingStrategy BySourceName { get; } = new((_, item, i) => SourceName(item, i));

    /// <summary>Message type, local timestamp and position, e.g. <c>ADT_A01_20261217_142501123_000042</c>.</summary>
    public static FileNamingStrategy ByMessageTypeAndTimestamp { get; } = new((m, _, i) =>
        string.Create(CultureInfo.InvariantCulture, $"{m.MessageType.Replace(m.Encoding.ComponentSeparator, '_')}_{DateTime.Now:yyyyMMdd_HHmmssfff}_{i + 1:D6}"));

    /// <summary>Your own rule. The third argument is the message's 0-based position in the run.</summary>
    public static FileNamingStrategy Custom(Func<Hl7Message, Hl7SourceItem, long, string> name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return new(name);
    }

    public string GetFileName(Hl7Message message, Hl7SourceItem item, long index) => Sanitize(_name(message, item, index));

    private static string SourceName(Hl7SourceItem item, long index)
    {
        // The number of a message, as in batch.hl7#2. The rest of the name can hold a # too.
        string name = item.Id, part = string.Empty;
        string? file = Path.GetFileName(item.SourcePath);
        int hash = name.LastIndexOf('#');
        if (hash >= 0 && name != file && name.AsSpan(hash + 1).IndexOfAnyExceptInRange('0', '9') < 0)
            (name, part) = (name[..hash], name[(hash + 1)..]);

        // Only a file name has an extension: without this check, the database keys 10.1 and 10.2 would both become 10.
        if (name == file) name = Path.GetFileNameWithoutExtension(name);
        else if (name.EndsWith(".hl7", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length == 0) name = $"message_{index + 1:D6}";
        return part.Length > 0 ? $"{name}_{part}" : name;
    }

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3", // Windows reads these digits as 1, 2 and 3
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Linux limits names to 255 bytes, and one character can take 4; leave room for suffixes and extensions.</summary>
    internal static string Truncate(string name, int maxChars, int maxBytes)
    {
        int chars = 0, bytes = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            if (chars + rune.Utf16SequenceLength > maxChars || bytes + rune.Utf8SequenceLength > maxBytes) return name[..chars];
            chars += rune.Utf16SequenceLength;
            bytes += rune.Utf8SequenceLength;
        }
        return name;
    }

    /// <summary>Makes a file name valid on every OS: replaces <c>&lt;&gt;:"/\|?*</c> and control characters, and avoids Windows device names.</summary>
    public static string Sanitize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "message";
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            // Control characters and invisible formatting characters (e.g. U+202E right-to-left override, which can
            // make "a\u202Egpj.exe" display as "aexe.jpg") are replaced as well as characters Windows forbids.
            bool unsafeChar = char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format
                || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*';
            sb.Append(unsafeChar ? '_' : c);
        }

        string result = sb.ToString().Trim().TrimEnd('.');
        if (result.Length == 0) return "message";
        // Linux hides files whose name starts with a dot, and folder reads and transfers skip hidden files.
        if (result[0] == '.') result = "_" + result[1..];
        result = Truncate(result, maxChars: 150, maxBytes: 180).TrimEnd(' ', '.');
        string stem = result.Split('.')[0].TrimEnd(' ');
        return ReservedNames.Contains(stem) ? "_" + result : result;
    }
}
