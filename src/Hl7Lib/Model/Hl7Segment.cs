using System.Text;

namespace Hl7Lib;

/// <summary>One segment of a message, such as MSH, PID or OBX.</summary>
public sealed class Hl7Segment
{
    // Like fields, a segment keeps its line of text (_raw) until a field is needed.
    private List<Hl7Field>? _fields; // _fields[0] is field 1
    private string? _raw;

    private Hl7Segment(string name, Hl7Encoding encoding)
    {
        Name = name;
        Encoding = encoding;
    }

    /// <summary>The 3-character segment ID, e.g. <c>PID</c>.</summary>
    public string Name { get; }

    public Hl7Encoding Encoding { get; }

    /// <summary>True for MSH, FHS and BHS, whose first two fields hold the delimiters.</summary>
    public bool IsHeader => IsHeaderName(Name);

    /// <summary>The number of fields present, including empty ones before the last field.</summary>
    public int FieldCount => Fields.Count;

    public IReadOnlyList<Hl7Field> Fields => EnsureFields();

    /// <summary>Gets a field (1-based), adding empty fields if needed.</summary>
    public Hl7Field Field(int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, Hl7Path.MaxIndex);
        var fields = EnsureFields();
        while (fields.Count < number) fields.Add(Hl7Field.Parse(string.Empty, Encoding));
        return fields[number - 1];
    }

    /// <summary>Gets a field (1-based) without adding anything; null when it is not present.</summary>
    public Hl7Field? FieldOrNull(int number)
    {
        var fields = EnsureFields();
        return number >= 1 && number <= fields.Count ? fields[number - 1] : null;
    }

    /// <summary>
    /// Gets the plain-text value of a field or one of its parts (all numbers 1-based).
    /// When the addressed item still contains delimiters (e.g. a whole field with components),
    /// its encoded text is returned instead. Missing items return an empty string.
    /// </summary>
    public string GetValue(int field, int? component = null, int? subComponent = null, int? repetition = null)
    {
        return Plain(GetRawValue(field, component, subComponent, repetition));
    }

    /// <summary>Unescapes a value, unless it still contains delimiters.</summary>
    internal string Plain(string raw)
    {
        return raw.AsSpan().IndexOfAny(Encoding.RepetitionSeparator, Encoding.ComponentSeparator, Encoding.SubComponentSeparator) >= 0
            ? raw
            : Encoding.Unescape(raw);
    }

    /// <summary>Gets the encoded text of a field or one of its parts. Missing items return an empty string.</summary>
    public string GetRawValue(int field, int? component = null, int? subComponent = null, int? repetition = null)
    {
        ThrowIfSubComponentWithoutComponent(component, subComponent);
        return _fields is null
            ? ReadUnsplit(field, component, subComponent, repetition).ToString()
            : ReadSplit(field, component, subComponent, repetition);
    }

    /// <summary>The same as <see cref="GetRawValue"/>, without a copy of the text where that is possible.</summary>
    internal ReadOnlySpan<char> GetRawSpan(int field, int? component = null, int? subComponent = null, int? repetition = null) =>
        _fields is null ? ReadUnsplit(field, component, subComponent, repetition) : ReadSplit(field, component, subComponent, repetition);

    /// <summary>
    /// Reads the one value asked for straight from the text. Splitting a field with a huge number of delimiters just to look
    /// at one part would use many times the memory of the message itself.
    /// </summary>
    private ReadOnlySpan<char> ReadUnsplit(int field, int? component, int? subComponent, int? repetition)
    {
        if (field < 1) return default;
        if (IsHeader && field <= 2 && (component is not null || repetition is not null)) return default; // the delimiters have no parts
        if (IsHeader && field == 1) return _raw.AsSpan(3, 1);
        var raw = RawText.Part(_raw, Encoding.FieldSeparator, PartOf(field));
        return component is null && repetition is null ? raw : Hl7Field.SlicePart(raw, Encoding, repetition ?? 1, component, subComponent);
    }

    /// <summary>Where a field is in the text: part 1 is the segment ID. In a header, the first separator is a field itself.</summary>
    private int PartOf(int field) => IsHeader ? field : field + 1;

    private string ReadSplit(int field, int? component, int? subComponent, int? repetition)
    {
        var f = FieldOrNull(field);
        if (f is null) return string.Empty;
        return component is null && repetition is null ? f.Raw : f.GetRawPart(repetition ?? 1, component, subComponent);
    }

    private static void ThrowIfSubComponentWithoutComponent(int? component, int? subComponent)
    {
        if (subComponent is not null && component is null)
            throw new ArgumentException("A sub-component number needs a component number too.", nameof(subComponent));
    }

    /// <summary>
    /// True when the value holds something other than delimiters, spaces and the HL7 "delete this value" marker
    /// (<c>""</c>). A field such as <c>^^^</c> has no content.
    /// </summary>
    internal bool HasContent(int field, int? component = null) => HasContent(GetRawSpan(field, component), Encoding);

    internal static bool HasContent(ReadOnlySpan<char> raw, Hl7Encoding e)
    {
        foreach (var range in raw.SplitAny([e.RepetitionSeparator, e.ComponentSeparator, e.SubComponentSeparator]))
        {
            var part = raw[range].Trim();
            if (part.Length > 0 && !IsDeleteMarker(part)) return true;
        }
        return false;
    }

    /// <summary>True for <c>""</c>, which tells the receiver to delete the value it has.</summary>
    internal static bool IsDeleteMarker(ReadOnlySpan<char> raw) => raw.Trim().SequenceEqual("\"\"");

    /// <summary>
    /// Sets a field or one of its parts to plain text; delimiters and line breaks in the text are escaped.
    /// Missing fields, repetitions and components are added. Setting a whole field (no repetition or
    /// component given) replaces all of its repetitions.
    /// </summary>
    public void SetValue(int field, string? value, int? component = null, int? subComponent = null, int? repetition = null) =>
        SetRawValue(field, Encoding.Escape(value), component, subComponent, repetition);

    /// <summary>
    /// Sets a field or one of its parts to already-encoded text, e.g. <c>SMITH^JOHN</c> for a whole field.
    /// The text may only contain the delimiters that are valid below the addressed level.
    /// </summary>
    public void SetRawValue(int field, string? raw, int? component = null, int? subComponent = null, int? repetition = null)
    {
        raw ??= string.Empty;
        ArgumentOutOfRangeException.ThrowIfLessThan(field, 1);
        ThrowIfSubComponentWithoutComponent(component, subComponent);
        if (raw.Contains(Encoding.FieldSeparator) || raw.AsSpan().IndexOfAny(RawText.LineBreaksAndFraming) >= 0)
            throw new Hl7PathException("A value cannot contain the field separator, line breaks or MLLP framing characters (0x0B, 0x1C). Use SetValue to have them escaped.");

        bool wholeField = component is null && repetition is null;
        ReadOnlySpan<char> delimiters = [Encoding.RepetitionSeparator, Encoding.ComponentSeparator, Encoding.SubComponentSeparator];
        var forbidden = delimiters[..(subComponent is not null ? 3 : component is not null ? 2 : wholeField ? 0 : 1)];
        if (raw.AsSpan().IndexOfAny(forbidden) >= 0)
            throw new Hl7PathException("The value contains delimiters that are not valid at this level of the path.");

        if (TrySetInText(field, raw, component, subComponent, repetition)) return;

        var f = Field(field);
        if (wholeField)
        {
            f.Raw = raw;
            return;
        }
        var rep = f.Repetition(repetition ?? 1);
        if (component is not { } c)
        {
            rep.Raw = raw;
            return;
        }
        var comp = rep.Component(c);
        if (subComponent is { } s) comp.SetRawSubComponent(s, raw);
        else comp.Raw = raw;
    }

    /// <summary>
    /// Changes a value in a segment that is not split, by replacing that part of the text. Splitting it into fields would take
    /// many times the memory of the text, for as long as the message is kept.
    /// </summary>
    /// <returns>False when the change has to be made in the fields.</returns>
    private bool TrySetInText(int field, string raw, int? component, int? subComponent, int? repetition)
    {
        const int longest = 1000; // for a longer text, copying it for each change can take more time than splitting it once
        const int highest = 100;
        if (_fields is not null || _raw!.Length > longest || (IsHeader && field <= 2)
            || !IsUsual(field) || !IsUsual(repetition) || !IsUsual(component) || !IsUsual(subComponent)) return false;

        // The part to replace, and the delimiters to add in front of the new value when there are not that many parts yet.
        int start = 0, end = _raw.Length, added = 0;
        Span<char> missing = stackalloc char[4 * highest];
        Find(Encoding.FieldSeparator, PartOf(field), missing);
        if (repetition is not null || component is not null) Find(Encoding.RepetitionSeparator, repetition ?? 1, missing);
        if (component is { } c) Find(Encoding.ComponentSeparator, c, missing);
        if (subComponent is { } s) Find(Encoding.SubComponentSeparator, s, missing);
        _raw = string.Concat(_raw.AsSpan(0, start), missing[..added], raw, _raw.AsSpan(end));
        return true;

        static bool IsUsual(int? number) => number is null or (>= 1 and < highest);

        void Find(char separator, int number, Span<char> missing)
        {
            for (int n = 1; n < number; n++)
            {
                int i = _raw.AsSpan(start, end - start).IndexOf(separator);
                if (i < 0)
                {
                    missing.Slice(added, number - n).Fill(separator);
                    added += number - n;
                    start = end;
                    return;
                }
                start += i + 1;
            }
            int length = _raw.AsSpan(start, end - start).IndexOf(separator);
            if (length >= 0) end = start + length;
        }
    }

    /// <summary>Removes trailing empty fields, e.g. <c>PID|1||123|||</c> becomes <c>PID|1||123</c>.</summary>
    public void TrimTrailingEmptyFields()
    {
        int min = IsHeader ? 2 : 0;
        var fields = EnsureFields();
        while (fields.Count > min && fields[^1].IsEmpty) fields.RemoveAt(fields.Count - 1);
    }

    /// <summary>The segment as encoded text, without a segment terminator.</summary>
    public override string ToString()
    {
        var sb = new StringBuilder(Name);
        WriteTo(sb);
        return sb.ToString();
    }

    internal void WriteTo(StringBuilder sb)
    {
        int textStart = sb.Length;
        WriteFields(sb);

        // A framing character received inside a segment is kept, but at the end it would be followed by the segment
        // terminator, which is how MLLP marks the end of a message. That can happen once the fields after it are removed.
        int end = sb.Length;
        while (end > textStart && sb[end - 1] is Hl7Parser.MllpStart or Hl7Parser.MllpEnd) end--;
        if (end == sb.Length) return;
        string framing = sb.ToString(end, sb.Length - end);
        sb.Length = end;
        sb.Append(Encoding.Escape(framing));
    }

    private void WriteFields(StringBuilder sb)
    {
        if (_fields is null)
        {
            sb.Append(_raw, 3, _raw!.Length - 3); // untouched: write the original text
            return;
        }
        int start = 0;
        if (IsHeader)
        {
            // Field 1 is the field separator itself, so it is written once, followed by MSH-2.
            sb.Append(Encoding.FieldSeparator).Append(_fields[1].Raw);
            start = 2;
        }
        for (int i = start; i < _fields.Count; i++)
            sb.Append(Encoding.FieldSeparator).Append(_fields[i].Raw);
    }

    private List<Hl7Field> EnsureFields()
    {
        if (_fields is null)
        {
            string[] parts = _raw!.Split(Encoding.FieldSeparator);
            var fields = new List<Hl7Field>(Math.Max(parts.Length, 4));
            int first = 1;
            if (IsHeader)
            {
                fields.Add(Hl7Field.Literal(Encoding.FieldSeparator.ToString(), Encoding));
                fields.Add(Hl7Field.Literal(parts[1], Encoding));
                first = 2;
            }
            for (int i = first; i < parts.Length; i++) fields.Add(Hl7Field.Parse(parts[i], Encoding));
            (_fields, _raw) = (fields, null);
        }
        return _fields;
    }

    /// <summary>FHS, BHS, BTS and FTS mark batch files; they never belong inside a message.</summary>
    internal static bool IsBatchName(ReadOnlySpan<char> name) => name is "FHS" or "BHS" or "BTS" or "FTS";

    internal static bool IsHeaderName(string name) => name is "MSH" or "FHS" or "BHS";

    // The segments most messages are made of. A new copy of the name for each one would only be work for the garbage collector.
    private static readonly System.Collections.Frozen.FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> UsualNames =
        System.Collections.Frozen.FrozenSet.Create(StringComparer.Ordinal,
            "MSH", "MSA", "EVN", "PID", "PD1", "PV1", "PV2", "NK1", "AL1", "DG1", "PR1", "GT1", "IN1", "IN2", "IN3", "MRG", "ROL", "ORC", "OBR", "OBX",
            "NTE", "SPM", "TQ1", "TXA", "SCH", "RGS", "AIS", "AIL", "AIP", "AIG", "RXA", "RXO", "RXR", "RXE", "RXD", "FT1", "ACC", "DB1", "ZPI", "ERR")
        .GetAlternateLookup<ReadOnlySpan<char>>();

    private static string NameOf(string text)
    {
        var name = text.AsSpan(0, 3);
        return UsualNames.TryGetValue(name, out string? usual) ? usual : name.ToString();
    }

    /// <summary>Parses one segment line using the given delimiters.</summary>
    public static Hl7Segment Parse(string text, Hl7Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(encoding);
        if (text.Length < 3)
            throw new Hl7ParseException("A segment must start with a 3-character segment ID.");
        if (text.AsSpan().IndexOfAny('\r', '\n') >= 0)
            throw new Hl7ParseException("A single segment cannot contain line breaks.");

        string name = NameOf(text);
        // The text is not quoted: when a line break splits free text, "the segment ID" is really message content.
        if (name.Contains(encoding.FieldSeparator) || (text.Length > 3 && text[3] != encoding.FieldSeparator))
            throw new Hl7ParseException("The 3-character segment ID is not followed by the field separator.");
        if (text.AsSpan().Count(encoding.FieldSeparator) > Hl7Path.MaxIndex)
            throw new Hl7ParseException($"The segment has more than {Hl7Path.MaxIndex:N0} fields.");

        if (IsHeaderName(name) && (text.Length == 3 || !RawText.Part(text, encoding.FieldSeparator, 2).SequenceEqual(encoding.EncodingCharacters)))
            throw new Hl7ParseException($"{name}-2 does not match the message's encoding characters.");
        return new Hl7Segment(name, encoding) { _raw = text }; // fields are split on first use
    }

    /// <summary>Creates an empty segment with the given name.</summary>
    public static Hl7Segment Create(string name, Hl7Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(encoding);
        if (IsHeaderName(name))
            return Parse(name + encoding.FieldSeparator + encoding.EncodingCharacters, encoding);
        return Parse(name, encoding);
    }
}
