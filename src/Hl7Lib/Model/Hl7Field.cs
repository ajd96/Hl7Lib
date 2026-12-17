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

    /// <summary>True when the field is empty.</summary>
    public bool IsEmpty => _literal is null && (_repetitions is null ? _raw!.Length == 0 : _repetitions.TrueForAll(r => r.IsEmpty));

    /// <summary>The field as encoded text, including all repetitions and delimiters.</summary>
    public string Raw
    {
        get => _literal ?? _raw ?? string.Join(Encoding.RepetitionSeparator, _repetitions!.Select(r => r.Raw));
        set
        {
            ThrowIfDelimiterField();
            _repetitions = null;
            _raw = value ?? string.Empty;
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
        get => string.Join(Encoding.ComponentSeparator, _components.Select(c => c.Raw));
        set
        {
            _components.Clear();
            foreach (string part in (value ?? string.Empty).Split(Encoding.ComponentSeparator))
                _components.Add(Hl7Component.Parse(part, Encoding));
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

    internal static Hl7Repetition Parse(string raw, Hl7Encoding encoding) => new(encoding) { Raw = raw };

    internal static Hl7Repetition FromValue(string? value, Hl7Encoding encoding) => new(encoding) { Value = value ?? string.Empty };

    public override string ToString() => Raw;
}

/// <summary>One component: a list of sub-components.</summary>
public sealed class Hl7Component
{
    private readonly List<string> _subComponents = []; // encoded text

    private Hl7Component(Hl7Encoding encoding) => Encoding = encoding;

    internal Hl7Encoding Encoding { get; }

    public int SubComponentCount => _subComponents.Count;

    public bool IsEmpty => _subComponents.All(s => s.Length == 0);

    public string Raw
    {
        get => string.Join(Encoding.SubComponentSeparator, _subComponents);
        set
        {
            _subComponents.Clear();
            _subComponents.AddRange((value ?? string.Empty).Split(Encoding.SubComponentSeparator));
        }
    }

    /// <summary>Plain text when there is a single sub-component; otherwise the encoded text.</summary>
    public string Value
    {
        get => _subComponents.Count == 1 ? Encoding.Unescape(_subComponents[0]) : Raw;
        set
        {
            _subComponents.Clear();
            _subComponents.Add(Encoding.Escape(value));
        }
    }

    /// <summary>Gets the plain text of a sub-component (1-based); empty when it does not exist.</summary>
    public string GetSubComponent(int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, Hl7Path.MaxIndex);
        return number <= _subComponents.Count ? Encoding.Unescape(_subComponents[number - 1]) : string.Empty;
    }

    internal string GetRawSubComponent(int number) =>
        number <= _subComponents.Count ? _subComponents[number - 1] : string.Empty;

    /// <summary>Sets the plain text of a sub-component (1-based), adding empty ones if needed.</summary>
    public void SetSubComponent(int number, string? value) => SetRawSubComponent(number, Encoding.Escape(value));

    internal void SetRawSubComponent(int number, string raw)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(number, Hl7Path.MaxIndex);
        if (raw.Contains(Encoding.SubComponentSeparator))
            throw new Hl7PathException("A sub-component value cannot contain the sub-component separator.");
        while (_subComponents.Count < number) _subComponents.Add(string.Empty);
        _subComponents[number - 1] = raw;
    }

    internal static Hl7Component Parse(string raw, Hl7Encoding encoding) => new(encoding) { Raw = raw };

    internal static Hl7Component FromValue(string? value, Hl7Encoding encoding) => new(encoding) { Value = value ?? string.Empty };

    public override string ToString() => Raw;
}
