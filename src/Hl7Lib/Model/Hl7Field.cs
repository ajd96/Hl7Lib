namespace Hl7Lib;

/// <summary>
/// One field of a segment. A field holds one or more repetitions (separated by <c>~</c>),
/// each repetition holds components (<c>^</c>) and each component holds sub-components (<c>&amp;</c>).
/// </summary>
/// <remarks>Values are kept in their encoded form so unchanged data is written back exactly as it was read.</remarks>
public sealed class Hl7Field
{
    // A field stays as its encoded text (_raw) until something needs its parts, so parsing a message
    // allocates very little and untouched fields are written back exactly as they were read.
    private List<Hl7Repetition>? _repetitions;
    private string? _raw = string.Empty;
    private string? _literal; // MSH-1 and MSH-2 are not split into parts

    internal Hl7Field(Hl7Encoding encoding) => Encoding = encoding;

    internal Hl7Encoding Encoding { get; set; }

    /// <summary>True for MSH-1 and MSH-2, which hold the delimiters themselves and cannot be changed.</summary>
    public bool IsDelimiterField => _literal is not null;

    public IReadOnlyList<Hl7Repetition> Repetitions => _literal is null ? Expand() : [];

    /// <summary>True when the field holds nothing, or nothing but delimiters (<c>^^</c>).</summary>
    public bool IsEmpty => _literal is null && (_repetitions is null
        ? _raw.AsSpan().IndexOfAnyExcept(Encoding.RepetitionSeparator, Encoding.ComponentSeparator, Encoding.SubComponentSeparator) < 0
        : _repetitions.TrueForAll(r => r.IsEmpty));

    /// <summary>The field as encoded text, including all repetitions and delimiters.</summary>
    public string Raw
    {
        get => _literal ?? _raw ?? (_repetitions!.Count == 1 ? _repetitions[0].Raw : string.Join(Encoding.RepetitionSeparator, _repetitions.Select(r => r.Raw)));
        set
        {
            ThrowIfDelimiterField();
            value ??= string.Empty;
            RawText.ThrowIfContains(value, Encoding.FieldSeparator);
            _repetitions = null;
            _raw = value;
        }
    }

    /// <summary>
    /// The field as plain text when it has no repetitions, components or sub-components;
    /// otherwise the encoded text (see <see cref="Raw"/>).
    /// </summary>
    public string Value
    {
        get
        {
            if (_literal is not null) return _literal;
            if (_repetitions is not null && _repetitions.Count == 1) return _repetitions[0].Value;
            string raw = Raw;
            return raw.AsSpan().IndexOfAny(Encoding.RepetitionSeparator, Encoding.ComponentSeparator, Encoding.SubComponentSeparator) >= 0
                ? raw
                : Encoding.Unescape(raw);
        }
        set
        {
            ThrowIfDelimiterField();
            _raw = null;
            _repetitions = [Hl7Repetition.FromValue(value, Encoding)];
        }
    }

    /// <summary>Gets a repetition (1-based), adding empty ones if needed.</summary>
    public Hl7Repetition Repetition(int number)
    {
        ThrowIfDelimiterField();
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, Hl7Path.MaxIndex);
        var reps = Expand();
        while (reps.Count < number) reps.Add(Hl7Repetition.Parse(string.Empty, Encoding));
        return reps[number - 1];
    }

    /// <summary>Adds a new repetition holding the given plain text and returns it.</summary>
    public Hl7Repetition AddRepetition(string? value = null)
    {
        ThrowIfDelimiterField();
        var reps = Expand();
        if (reps.Count == 1 && reps[0].IsEmpty) reps.Clear();
        var rep = Hl7Repetition.FromValue(value, Encoding);
        reps.Add(rep);
        return rep;
    }

    public void RemoveRepetition(int number)
    {
        ThrowIfDelimiterField();
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, Hl7Path.MaxIndex);
        var reps = Expand();
        if (number <= reps.Count) reps.RemoveAt(number - 1);
        if (reps.Count == 0) reps.Add(Hl7Repetition.Parse(string.Empty, Encoding));
    }

    /// <summary>Encoded text of a repetition, component or sub-component, read without splitting the field.</summary>
    internal string GetRawPart(int repetition, int? component, int? subComponent)
    {
        if (_literal is not null) return string.Empty;
        if (_repetitions is null) return SlicePart(_raw, Encoding, repetition, component, subComponent).ToString();

        // Already split: putting all of it together again to take one part out would take long for a field with many repetitions.
        if (repetition < 1 || repetition > _repetitions.Count) return string.Empty;
        var rep = _repetitions[repetition - 1];
        if (component is not { } c) return rep.Raw;
        if (c < 1 || c > rep.Components.Count) return string.Empty;
        var part = rep.Components[c - 1];
        return subComponent is { } s ? part.GetRawSubComponent(s) : part.Raw;
    }

    internal static ReadOnlySpan<char> SlicePart(ReadOnlySpan<char> field, Hl7Encoding e, int repetition, int? component, int? subComponent)
    {
        var part = RawText.Part(field, e.RepetitionSeparator, repetition);
        if (component is { } c) part = RawText.Part(part, e.ComponentSeparator, c);
        if (component is not null && subComponent is { } s) part = RawText.Part(part, e.SubComponentSeparator, s);
        return part;
    }

    internal static Hl7Field Parse(string raw, Hl7Encoding encoding) => new(encoding) { _raw = raw };

    internal static Hl7Field Literal(string value, Hl7Encoding encoding) => new(encoding) { _literal = value, _raw = null };

    private List<Hl7Repetition> Expand()
    {
        if (_repetitions is null)
        {
            string[] parts = _raw!.Split(Encoding.RepetitionSeparator);
            _repetitions = new List<Hl7Repetition>(parts.Length);
            foreach (string part in parts) _repetitions.Add(Hl7Repetition.Parse(part, Encoding));
            _raw = null;
        }
        return _repetitions;
    }

    private void ThrowIfDelimiterField()
    {
        if (_literal is not null)
            throw new Hl7PathException("MSH-1 and MSH-2 hold the message delimiters and cannot be changed.");
    }

    public override string ToString() => Raw;
}

/// <summary>One repetition of a field: a list of components.</summary>
public sealed class Hl7Repetition
{
    private readonly List<Hl7Component> _components = [];

    private Hl7Repetition(Hl7Encoding encoding) => Encoding = encoding;

    internal Hl7Encoding Encoding { get; }

    public IReadOnlyList<Hl7Component> Components => _components;

    public bool IsEmpty => _components.All(c => c.IsEmpty);

    public string Raw
    {
        get => _components.Count == 1 ? _components[0].Raw : string.Join(Encoding.ComponentSeparator, _components.Select(c => c.Raw));
        set
        {
            value ??= string.Empty;
            RawText.ThrowIfContains(value, Encoding.FieldSeparator, Encoding.RepetitionSeparator);
            _components.Clear();
            SplitInto(value);
        }
    }

    /// <summary>Plain text when there is a single component; otherwise the encoded text.</summary>
    public string Value
    {
        get => _components.Count == 1 ? _components[0].Value : Raw;
        set
        {
            _components.Clear();
            _components.Add(Hl7Component.FromValue(value, Encoding));
        }
    }

    /// <summary>Gets a component (1-based), adding empty ones if needed.</summary>
    public Hl7Component Component(int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, Hl7Path.MaxIndex);
        while (_components.Count < number) _components.Add(Hl7Component.Parse(string.Empty, Encoding));
        return _components[number - 1];
    }

    private void SplitInto(string raw)
    {
        foreach (string part in raw.Split(Encoding.ComponentSeparator))
            _components.Add(Hl7Component.Parse(part, Encoding));
    }

    internal static Hl7Repetition Parse(string raw, Hl7Encoding encoding)
    {
        var rep = new Hl7Repetition(encoding);
        rep.SplitInto(raw);
        return rep;
    }

    internal static Hl7Repetition FromValue(string? value, Hl7Encoding encoding) => new(encoding) { Value = value ?? string.Empty };

    public override string ToString() => Raw;
}

/// <summary>One component: a list of sub-components.</summary>
public sealed class Hl7Component
{
    // Kept as encoded text until a sub-component is changed, so a field with very many components stays small.
    private string _raw = string.Empty;
    private List<string>? _subComponents; // encoded text

    private Hl7Component(Hl7Encoding encoding) => Encoding = encoding;

    internal Hl7Encoding Encoding { get; }

    public int SubComponentCount => _subComponents?.Count ?? _raw.AsSpan().Count(Encoding.SubComponentSeparator) + 1;

    public bool IsEmpty => _subComponents is null
        ? _raw.AsSpan().IndexOfAnyExcept(Encoding.SubComponentSeparator) < 0
        : _subComponents.TrueForAll(s => s.Length == 0);

    /// <summary>The component as encoded text. It may contain sub-component separators but no higher-level delimiters or line breaks.</summary>
    /// <exception cref="Hl7PathException">The text contains a delimiter or line break that is not valid here.</exception>
    public string Raw
    {
        get => _subComponents is null ? _raw : string.Join(Encoding.SubComponentSeparator, _subComponents);
        set
        {
            value ??= string.Empty;
            RawText.ThrowIfContains(value, Encoding.FieldSeparator, Encoding.RepetitionSeparator, Encoding.ComponentSeparator);
            _raw = value;
            _subComponents = null;
        }
    }

    /// <summary>Plain text when there is a single sub-component; otherwise the encoded text.</summary>
    public string Value
    {
        get => SubComponentCount == 1 ? Encoding.Unescape(Raw) : Raw;
        set
        {
            _raw = Encoding.Escape(value);
            _subComponents = null;
        }
    }

    /// <summary>Gets the plain text of a sub-component (1-based); empty when it does not exist.</summary>
    public string GetSubComponent(int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, Hl7Path.MaxIndex);
        return Encoding.Unescape(GetRawSubComponent(number));
    }

    internal string GetRawSubComponent(int number) =>
        _subComponents is null ? RawText.Part(_raw, Encoding.SubComponentSeparator, number).ToString()
        : number >= 1 && number <= _subComponents.Count ? _subComponents[number - 1] : string.Empty;

    /// <summary>Sets the plain text of a sub-component (1-based), adding empty ones if needed.</summary>
    public void SetSubComponent(int number, string? value) => SetRawSubComponent(number, Encoding.Escape(value));

    internal void SetRawSubComponent(int number, string raw)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, Hl7Path.MaxIndex);
        RawText.ThrowIfContains(raw, Encoding.FieldSeparator, Encoding.RepetitionSeparator, Encoding.ComponentSeparator, Encoding.SubComponentSeparator);
        _subComponents ??= [.. _raw.Split(Encoding.SubComponentSeparator)];
        while (_subComponents.Count < number) _subComponents.Add(string.Empty);
        _subComponents[number - 1] = raw;
    }

    internal static Hl7Component Parse(string raw, Hl7Encoding encoding) => new(encoding) { _raw = raw };

    internal static Hl7Component FromValue(string? value, Hl7Encoding encoding) => new(encoding) { Value = value ?? string.Empty };

    public override string ToString() => Raw;
}

/// <summary>Helpers for encoded text.</summary>
internal static class RawText
{
    /// <summary>Characters that would break up a message if written inside a segment.</summary>
    public static readonly System.Buffers.SearchValues<char> LineBreaksAndFraming =
        System.Buffers.SearchValues.Create(['\r', '\n', Hl7Parser.MllpStart, Hl7Parser.MllpEnd]);

    /// <summary>The n-th (1-based) part of delimited text, without splitting the rest; empty when there are fewer parts.</summary>
    public static ReadOnlySpan<char> Part(ReadOnlySpan<char> text, char separator, int number)
    {
        if (number < 1) return default;
        for (int n = 1; n < number; n++)
        {
            int i = text.IndexOf(separator);
            if (i < 0) return default;
            text = text[(i + 1)..];
        }
        int end = text.IndexOf(separator);
        return end < 0 ? text : text[..end];
    }

    /// <summary>
    /// Refuses line breaks, MLLP framing characters and higher-level delimiters in encoded text: a line break would start
    /// a new, forged segment when the message is written, and a framing character could end the message early.
    /// </summary>
    public static void ThrowIfContains(string raw, params ReadOnlySpan<char> delimiters)
    {
        if (raw.AsSpan().IndexOfAny(LineBreaksAndFraming) >= 0)
            throw new Hl7PathException("Encoded text cannot contain line breaks or MLLP framing characters (0x0B, 0x1C). Set the value as plain text to have them escaped.");
        if (raw.AsSpan().IndexOfAny(delimiters) >= 0)
            throw new Hl7PathException("The text contains delimiters that are not valid at this level. Set it as plain text to have them escaped.");
    }
}
