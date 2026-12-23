using System.Globalization;
using System.Text.RegularExpressions;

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
public sealed partial record Hl7Path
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

    [GeneratedRegex(@"^(?<seg>[A-Za-z][A-Za-z0-9]{2})(\[(?<occ>\d+)\])?[-.](?<field>\d+)(\((?<rep>\d+)\))?([-.](?<comp>\d+))?([-.](?<sub>\d+))?$")]
    private static partial Regex PathRegex();

    // Paths are usually a small fixed set ("PID-5-1", "MSH-10"...) used for every message, so cache them.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Hl7Path> Cache = new(StringComparer.Ordinal);
    private const int MaxCacheSize = 4096;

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
        if (Cache.Count < MaxCacheSize) Cache.TryAdd(path!, result);
        return result;
    }

    public static bool TryParse(string? path, out Hl7Path result)
    {
        result = null!;
        if (string.IsNullOrWhiteSpace(path)) return false;
        var m = PathRegex().Match(path.Trim());
        if (!m.Success) return false;

        static int? Num(Group g) =>
            !g.Success ? null
            : int.TryParse(g.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n <= MaxIndex ? n
            : 0; // too large: rejected by the range check below
        int? occ = Num(m.Groups["occ"]);
        int field = Num(m.Groups["field"])!.Value;
        int? rep = Num(m.Groups["rep"]);
        int? comp = Num(m.Groups["comp"]);
        int? sub = Num(m.Groups["sub"]);

        if (occ < 1 || field < 1 || rep < 1 || comp < 1 || sub < 1) return false;

        result = new Hl7Path(m.Groups["seg"].Value.ToUpperInvariant(), occ, field, rep, comp, sub);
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
