namespace Hl7Lib;

/// <summary>
/// A location in a message, such as <c>PID-5-1</c>, <c>PID.5.1</c>, <c>OBX[2]-5</c> or <c>PID-3(2)-1</c>.
/// <list type="bullet">
/// <item><c>[n]</c> after the segment name picks the n-th segment with that name (default 1).</item>
/// <item><c>(n)</c> after the field number picks the n-th repetition of the field (default 1).</item>
/// <item>Then optional component and sub-component numbers.</item>
/// </list>
/// All numbers are 1-based, as in the HL7 standard. <c>-</c> and <c>.</c> are both accepted as separators.
/// </summary>
public sealed record Hl7Path
{
    private Hl7Path(string segmentName, int? segmentOccurrence, int field, int? repetition, int? component, int? subComponent)
    {
        SegmentName = segmentName;
        SegmentOccurrence = segmentOccurrence ?? 1;
        NamesOccurrence = segmentOccurrence is not null;
        Field = field;
        Repetition = repetition;
        Component = component;
        SubComponent = subComponent;
    }

    public string SegmentName { get; }
    public int SegmentOccurrence { get; }

    /// <summary>True for <c>OBX[1]-5</c>, false for <c>OBX-5</c>. Rules check every segment unless the path names one.</summary>
    internal bool NamesOccurrence { get; }
    public int Field { get; }

    /// <summary>The repetition, or null when the path did not name one (repetition 1 is then used).</summary>
    public int? Repetition { get; }
    public int? Component { get; }
    public int? SubComponent { get; }

    // Paths are usually a small fixed set ("PID-5-1", "MSH-10"...) used for every message, so cache them.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Hl7Path> Cache = new(StringComparer.Ordinal);
    private const int MaxCacheSize = 4096;
    private static int _cached; // the dictionary's own Count takes all of its locks

    /// <summary>
    /// The largest segment occurrence, field, repetition, component or sub-component number accepted (99,999).
    /// Stops a typo or hostile value such as <c>PID-5000000</c> from creating millions of empty fields.
    /// </summary>
    public const int MaxIndex = 99_999;

    public static Hl7Path Parse(string path)
    {
        if (path is not null && Cache.TryGetValue(path, out var cached)) return cached;
        if (!TryParse(path, out var result))
            throw new Hl7PathException($"'{path}' is not a valid HL7 path. Expected a form such as PID-5-1, OBX[2]-5 or PID-3(2)-1, with numbers from 1 to {MaxIndex:N0}.");
        if (Volatile.Read(ref _cached) < MaxCacheSize && Cache.TryAdd(path!, result)) Interlocked.Increment(ref _cached);
        return result;
    }

    public static bool TryParse(string? path, out Hl7Path result)
    {
        result = null!;
        if (string.IsNullOrWhiteSpace(path)) return false;
        var rest = path.AsSpan().Trim();
        if (rest.Length < 5 || !char.IsAsciiLetter(rest[0]) || !char.IsAsciiLetterOrDigit(rest[1]) || !char.IsAsciiLetterOrDigit(rest[2])) return false;
        string segment = rest[..3].ToString().ToUpperInvariant();
        rest = rest[3..];

        int? occ = null, rep = null, comp = null, sub = null;
        if (rest[0] == '[' && !TryNumber(ref rest, ']', out occ)) return false;
        if (rest.IsEmpty || rest[0] is not ('-' or '.') || !TryNumber(ref rest, null, out int? field)) return false;
        if (!rest.IsEmpty && rest[0] == '(' && !TryNumber(ref rest, ')', out rep)) return false;
        if (!rest.IsEmpty && (rest[0] is not ('-' or '.') || !TryNumber(ref rest, null, out comp))) return false;
        if (!rest.IsEmpty && (rest[0] is not ('-' or '.') || !TryNumber(ref rest, null, out sub))) return false;
        if (!rest.IsEmpty) return false;

        result = new Hl7Path(segment, occ, field!.Value, rep, comp, sub);
        return true;
    }

    /// <summary>
    /// Takes one character, a number from 1 to <see cref="MaxIndex"/> and, if given, the closing character off the start of the text.
    /// </summary>
    private static bool TryNumber(ref ReadOnlySpan<char> text, char? close, out int? number)
    {
        number = null;
        text = text[1..];
        int digits = 0, value = 0;
        for (; digits < text.Length && char.IsAsciiDigit(text[digits]); digits++)
        {
            value = value * 10 + (text[digits] - '0');
            if (value > MaxIndex) return false;
        }
        if (value < 1) return false; // also when there are no digits
        text = text[digits..];
        if (close is { } c)
        {
            if (text.IsEmpty || text[0] != c) return false;
            text = text[1..];
        }
        number = value;
        return true;
    }

    public override string ToString()
    {
        string s = SegmentName;
        if (NamesOccurrence) s += $"[{SegmentOccurrence}]";
        s += $"-{Field}";
        if (Repetition is { } r) s += $"({r})";
        if (Component is { } c) s += $"-{c}";
        if (SubComponent is { } sc) s += $"-{sc}";
        return s;
    }
}
