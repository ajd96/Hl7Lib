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
        string raw = GetRawValue(field, component, subComponent, repetition);
        return raw.AsSpan().IndexOfAny(Encoding.RepetitionSeparator, Encoding.ComponentSeparator, Encoding.SubComponentSeparator) >= 0
            ? raw
            : Encoding.Unescape(raw);
    }

    /// <summary>Gets the encoded text of a field or one of its parts. Missing items return an empty string.</summary>
    public string GetRawValue(int field, int? component = null, int? subComponent = null, int? repetition = null)
    {
        var f = FieldOrNull(field);
        if (f is null) return string.Empty;
        if (component is null && repetition is null) return f.Raw;
        if (f.IsDelimiterField) return string.Empty;

        int r = repetition ?? 1;
        if (r < 1 || r > f.Repetitions.Count) return string.Empty;
        var rep = f.Repetitions[r - 1];
        if (component is not { } c) return rep.Raw;
        if (c < 1 || c > rep.Components.Count) return string.Empty;
        var comp = rep.Components[c - 1];
        return subComponent is { } s ? (s >= 1 ? comp.GetRawSubComponent(s) : string.Empty) : comp.Raw;
    }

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
        if (raw.IndexOfAny([Encoding.FieldSeparator, '\r', '\n']) >= 0)
            throw new Hl7PathException("A value cannot contain the field separator or line breaks. Use SetValue to have them escaped.");

        bool wholeField = component is null && repetition is null;
        char[] forbidden = subComponent is not null && component is not null
            ? [Encoding.RepetitionSeparator, Encoding.ComponentSeparator, Encoding.SubComponentSeparator]
            : component is not null
                ? [Encoding.RepetitionSeparator, Encoding.ComponentSeparator]
                : wholeField ? [] : [Encoding.RepetitionSeparator];
        if (forbidden.Length > 0 && raw.IndexOfAny(forbidden) >= 0)
            throw new Hl7PathException("The value contains delimiters that are not valid at this level of the path.");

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
            _fields = new List<Hl7Field>(Math.Max(parts.Length - 1, 4));
            for (int i = 1; i < parts.Length; i++) _fields.Add(Hl7Field.Parse(parts[i], Encoding));
            _raw = null;
        }
        return _fields;
    }

    internal static bool IsHeaderName(string name) => name is "MSH" or "FHS" or "BHS";

    /// <summary>Parses one segment line using the given delimiters.</summary>
    public static Hl7Segment Parse(string text, Hl7Encoding encoding)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(encoding);
        if (text.Length < 3)
            throw new Hl7ParseException("A segment must start with a 3-character segment ID.");
        if (text.AsSpan().IndexOfAny('\r', '\n') >= 0)
            throw new Hl7ParseException("A single segment cannot contain line breaks.");

        string name = text[..3];
        if (text.Length > 3 && text[3] != encoding.FieldSeparator)
            throw new Hl7ParseException($"Segment '{SafeName(name)}' is not followed by the field separator.");

        var segment = new Hl7Segment(name, encoding);
        if (!IsHeaderName(name))
        {
            segment._raw = text; // fields are split on first use
            return segment;
        }

        string[] parts = text.Split(encoding.FieldSeparator);
        if (parts.Length < 2 || parts[1] != encoding.EncodingCharacters)
            throw new Hl7ParseException($"{name}-2 does not match the message's encoding characters.");
        segment._fields = new List<Hl7Field>(parts.Length + 1)
        {
            Hl7Field.Literal(encoding.FieldSeparator.ToString(), encoding),
            Hl7Field.Literal(parts[1], encoding),
        };
        for (int i = 2; i < parts.Length; i++) segment._fields.Add(Hl7Field.Parse(parts[i], encoding));
        return segment;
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

    // Segment IDs are structural, not patient data, but stay defensive with anything odd.
    internal static string SafeName(string name) =>
        name.All(c => char.IsAsciiLetterOrDigit(c)) ? name : "(invalid segment ID)";
}
