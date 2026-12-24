using System.Text;

namespace Hl7Lib;

/// <summary>
/// An HL7 v2 message: an ordered list of segments starting with MSH.
/// </summary>
/// <remarks>
/// A message is not thread-safe, even for reading: segments and fields are split into parts the first
/// time they are read. The batch pipeline gives each message to a single worker, so no locking is needed
/// there. To use one message on several threads, give each thread its own <see cref="Clone"/>.
/// </remarks>
public sealed class Hl7Message
{
    private readonly List<Hl7Segment> _segments;

    // The index of the segment that GetSegment found last, and its occurrence number (0 for none). Programs often read OBX[1],
    // OBX[2], OBX[3] and so on in turn; counting from the start each time takes long in a message with thousands of them.
    // One number, so that it can never be half changed.
    private long _found;

    private Hl7Message(Hl7Encoding encoding, List<Hl7Segment> segments)
    {
        Encoding = encoding;
        _segments = segments;
    }

    /// <summary>The delimiters declared in this message's MSH-1 and MSH-2.</summary>
    public Hl7Encoding Encoding { get; }

    public IReadOnlyList<Hl7Segment> Segments => _segments;

    /// <summary>The MSH segment.</summary>
    public Hl7Segment Header => _segments[0];

    /// <summary>The message type from MSH-9, e.g. <c>ADT^A01</c> (message code and trigger event).</summary>
    public string MessageType
    {
        get
        {
            string code = Header.GetValue(9, 1);
            string trigger = Header.GetValue(9, 2);
            return trigger.Length == 0 ? code : code + Encoding.ComponentSeparator + trigger;
        }
    }

    /// <summary>The message control ID from MSH-10.</summary>
    public string ControlId => Header.GetValue(10);

    /// <summary>The HL7 version from MSH-12, e.g. <c>2.5.1</c>.</summary>
    public string Version => Header.GetValue(12, 1);

    // ----- Parsing -----------------------------------------------------------------------

    /// <summary>Parses a message. Accepts CR, LF or CRLF segment endings and strips MLLP framing.</summary>
    /// <exception cref="Hl7ParseException">The text is not a well-formed HL7 v2 message.</exception>
    public static Hl7Message Parse(string text) => Hl7Parser.Parse(text);

    public static bool TryParse(string? text, out Hl7Message message, out string? error)
    {
        try
        {
            message = Hl7Parser.Parse(text ?? string.Empty);
            error = null;
            return true;
        }
        catch (Hl7ParseException ex)
        {
            message = null!;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Creates a new message with an MSH segment and the given delimiters (standard ones by default).</summary>
    public static Hl7Message Create(string messageType, string controlId, string version = "2.5.1", Hl7Encoding? encoding = null)
    {
        encoding ??= Hl7Encoding.Default;
        var msh = Hl7Segment.Create("MSH", encoding);
        var message = new Hl7Message(encoding, [msh]);
        msh.SetValue(7, DateTimeOffset.Now.ToString("yyyyMMddHHmmsszzz", System.Globalization.CultureInfo.InvariantCulture).Replace(":", "", StringComparison.Ordinal));
        msh.SetRawValue(9, messageType);
        msh.SetValue(10, controlId);
        msh.SetValue(11, "P");
        msh.SetValue(12, version);
        return message;
    }

    internal static Hl7Message FromSegments(Hl7Encoding encoding, List<Hl7Segment> segments) => new(encoding, segments);

    // ----- Path access -------------------------------------------------------------------

    /// <summary>
    /// Gets a value by path, e.g. <c>PID-5-1</c>, <c>OBX[2]-5</c> or <c>PID-3(2)-1</c>.
    /// Returns plain text (escape sequences decoded) or, when the addressed item still has parts,
    /// its encoded text. Returns an empty string if the segment or value does not exist.
    /// </summary>
    public string GetValue(string path)
    {
        var p = Hl7Path.Parse(path);
        return FindSegment(p)?.GetValue(p.Field, p.Component, p.SubComponent, p.Repetition) ?? string.Empty;
    }

    /// <summary>Gets the encoded text at a path, with escape sequences left as they are.</summary>
    public string GetRawValue(string path)
    {
        var p = Hl7Path.Parse(path);
        return FindSegment(p)?.GetRawValue(p.Field, p.Component, p.SubComponent, p.Repetition) ?? string.Empty;
    }

    /// <summary>Indexer shortcut for <see cref="GetValue"/> and <see cref="SetValue"/>.</summary>
    public string this[string path]
    {
        get => GetValue(path);
        set => SetValue(path, value);
    }

    /// <summary>
    /// Sets plain text at a path; delimiters in the text are escaped. Missing fields and components are added.
    /// </summary>
    /// <exception cref="Hl7PathException">The segment does not exist, or the path is MSH-1/MSH-2.</exception>
    public Hl7Message SetValue(string path, string? value)
    {
        var p = Hl7Path.Parse(path);
        RequireSegment(p).SetValue(p.Field, value, p.Component, p.SubComponent, p.Repetition);
        return this;
    }

    /// <summary>Sets already-encoded text at a path, e.g. <c>SetRawValue("PID-5", "SMITH^JOHN")</c>.</summary>
    public Hl7Message SetRawValue(string path, string? raw)
    {
        var p = Hl7Path.Parse(path);
        RequireSegment(p).SetRawValue(p.Field, raw, p.Component, p.SubComponent, p.Repetition);
        return this;
    }

    /// <summary>Sets a value on every segment with the path's segment name (the [n] occurrence is ignored).</summary>
    public int SetValueInAll(string path, string? value)
    {
        var p = Hl7Path.Parse(path);
        int count = 0;
        foreach (var seg in GetSegments(p.SegmentName))
        {
            seg.SetValue(p.Field, value, p.Component, p.SubComponent, p.Repetition);
            count++;
        }
        return count;
    }

    // ----- Segments ----------------------------------------------------------------------

    public bool HasSegment(string name) => _segments.Exists(s => s.Name == name);

    /// <summary>Gets the n-th segment (1-based) with the given name, or null.</summary>
    public Hl7Segment? GetSegment(string name, int occurrence = 1)
    {
        if (occurrence < 1) return null;

        // Start at the segment found last time when it is on the way to this one.
        var (index, seen) = ((int)(_found >> 32), (int)_found);
        if (seen < 1 || seen > occurrence || index >= _segments.Count || _segments[index].Name != name) (index, seen) = (0, 1);
        for (; index < _segments.Count; index++)
        {
            if (_segments[index].Name != name || seen++ < occurrence) continue;
            _found = ((long)index << 32) | (uint)occurrence;
            return _segments[index];
        }
        return null;
    }

    public IEnumerable<Hl7Segment> GetSegments(string name) => _segments.Where(s => s.Name == name);

    /// <summary>Adds a segment at the end, e.g. <c>AddSegment("ZXX|1|Custom")</c> or <c>AddSegment("NTE")</c>.</summary>
    public Hl7Segment AddSegment(string segmentText)
    {
        var seg = ParseNewSegment(segmentText);
        _segments.Add(seg);
        return seg;
    }

    /// <summary>Inserts a segment at a 0-based position (position 0 is reserved for MSH).</summary>
    public Hl7Segment InsertSegment(int index, string segmentText)
    {
        if (index < 1 || index > _segments.Count)
            throw new ArgumentOutOfRangeException(nameof(index), "Segments can be inserted from position 1 (after MSH) to the end.");
        var seg = ParseNewSegment(segmentText);
        _segments.Insert(index, seg);
        _found = 0;
        return seg;
    }

    /// <summary>Inserts a segment after the last segment with the given name (or at the end if there is none).</summary>
    public Hl7Segment InsertSegmentAfter(string existingName, string segmentText)
    {
        int idx = _segments.FindLastIndex(s => s.Name == existingName);
        return idx < 0 ? AddSegment(segmentText) : InsertSegment(idx + 1, segmentText);
    }

    public bool RemoveSegment(Hl7Segment segment)
    {
        if (ReferenceEquals(segment, Header)) throw new InvalidOperationException("The MSH segment cannot be removed.");
        _found = 0;
        return _segments.Remove(segment);
    }

    /// <summary>Removes every segment with the given name and returns how many were removed.</summary>
    public int RemoveSegments(string name)
    {
        if (name == "MSH") throw new InvalidOperationException("The MSH segment cannot be removed.");
        _found = 0;
        return _segments.RemoveAll(s => s.Name == name);
    }

    /// <summary>Removes every segment that matches, apart from MSH, in one pass.</summary>
    internal void RemoveSegmentsWhere(Predicate<Hl7Segment> match)
    {
        var header = Header;
        _found = 0;
        _segments.RemoveAll(s => !ReferenceEquals(s, header) && match(s));
    }

    // ----- Output ------------------------------------------------------------------------

    /// <summary>
    /// The message as HL7 text. Each segment ends with a carriage return, as the standard requires. When you have changed the
    /// character set (MSH-18), characters written as <c>\Xhh\</c> bytes of the old one are written as ordinary characters.
    /// </summary>
    public override string ToString() => ToString(Hl7Parser.SegmentTerminator);

    /// <summary>The message as text with a custom segment terminator (e.g. <c>"\r\n"</c> for display).</summary>
    public string ToString(string segmentTerminator)
    {
        var sb = new StringBuilder(_segments.Count * 80);
        bool charsetChanged = Encoding.IsCharsetChanged(Header.GetRawValue(18, 1));
        foreach (var s in _segments)
        {
            if (charsetChanged)
            {
                sb.Append(Encoding.WithoutCharsetBytes(s.ToString()));
            }
            else
            {
                sb.Append(s.Name);
                s.WriteTo(sb);
            }
            sb.Append(segmentTerminator);
        }
        return sb.ToString();
    }

    /// <summary>A deep copy of the message.</summary>
    public Hl7Message Clone() => Parse(ToString());

    private Hl7Segment? FindSegment(Hl7Path p) => GetSegment(p.SegmentName, p.SegmentOccurrence);

    private Hl7Segment RequireSegment(Hl7Path p) =>
        FindSegment(p) ?? throw new Hl7PathException(
            $"The message has no {p.SegmentName} segment" +
            (p.SegmentOccurrence > 1 ? $" number {p.SegmentOccurrence}" : string.Empty) +
            ". Add it with AddSegment first.");

    private Hl7Segment ParseNewSegment(string segmentText)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentText);
        if (_segments.Count >= Hl7Path.MaxIndex)
            throw new InvalidOperationException($"A message can have at most {Hl7Path.MaxIndex:N0} segments.");
        if (segmentText.AsSpan().IndexOfAny(Hl7Parser.MllpStart, Hl7Parser.MllpEnd) >= 0)
            throw new Hl7ParseException("A segment cannot contain MLLP framing characters (0x0B, 0x1C). Set the value as plain text to have them escaped.");
        string name = segmentText.Length >= 3 ? segmentText[..3] : segmentText;
        if (Hl7Segment.IsHeaderName(name) || Hl7Segment.IsBatchName(name))
            throw new InvalidOperationException("A message can only have one MSH segment, and FHS/BHS/BTS/FTS belong to batch files.");
        return segmentText.Length == 3 ? Hl7Segment.Create(segmentText, Encoding) : Hl7Segment.Parse(segmentText, Encoding);
    }
}
