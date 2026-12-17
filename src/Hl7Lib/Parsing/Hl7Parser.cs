namespace Hl7Lib;

/// <summary>Turns HL7 text into <see cref="Hl7Message"/> objects.</summary>
public static class Hl7Parser
{
    /// <summary>The standard segment terminator: carriage return.</summary>
    public const string SegmentTerminator = "\r";

    private const char MllpStart = '\x0B';
    private const char MllpEnd = '\x1C';
    private static readonly char[] MllpChars = [MllpStart, MllpEnd];

    /// <summary>Parses exactly one message.</summary>
    public static Hl7Message Parse(string text)
    {
        var lines = SplitLines(text);
        if (lines.Count == 0) throw new Hl7ParseException("The message is empty.");

        string first = lines[0];
        if (!first.StartsWith("MSH", StringComparison.Ordinal))
        {
            if (first.StartsWith("FHS", StringComparison.Ordinal) || first.StartsWith("BHS", StringComparison.Ordinal))
                throw new Hl7ParseException("The text is a batch file. Use Hl7Parser.ParseMany or Hl7BatchSplitter to read it.");
            throw new Hl7ParseException("A message must start with an MSH segment.");
        }

        var encoding = Hl7Encoding.FromHeaderSegment(first);
        var segments = new List<Hl7Segment>(lines.Count);
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0 && lines[i].StartsWith("MSH", StringComparison.Ordinal))
                throw new Hl7ParseException("The text contains more than one message. Use Hl7Parser.ParseMany to read it.");
            try
            {
                segments.Add(Hl7Segment.Parse(lines[i], encoding));
            }
            catch (Hl7ParseException ex)
            {
                throw new Hl7ParseException($"Segment {i + 1}: {ex.Message}", ex);
            }
        }
        return Hl7Message.FromSegments(encoding, segments);
    }

    /// <summary>Parses text holding one or more messages, with or without FHS/BHS batch headers.</summary>
    public static IReadOnlyList<Hl7Message> ParseMany(string text) =>
        Hl7BatchSplitter.Split(text).Select(Parse).ToList();

    /// <summary>Splits text into segment lines, accepting CR, LF and CRLF, and dropping blank lines and MLLP framing.</summary>
    internal static List<string> SplitLines(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text)) return result;

        ReadOnlySpan<char> span = text.AsSpan();
        if (span.Length > 0 && span[0] == '\uFEFF') span = span[1..];

        int start = 0;
        for (int i = 0; i <= span.Length; i++)
        {
            if (i < span.Length && span[i] != '\r' && span[i] != '\n') continue;

            var line = span[start..i].Trim(MllpChars);
            if (!line.IsWhiteSpace()) result.Add(line.ToString());

            if (i < span.Length - 1 && span[i] == '\r' && span[i + 1] == '\n') i++;
            start = i + 1;
        }
        return result;
    }
}

/// <summary>Splits text holding several messages (optionally wrapped in FHS/BHS ... BTS/FTS) into single messages.</summary>
public static class Hl7BatchSplitter
{
    /// <summary>Returns the text of each message, with segments separated by carriage returns.</summary>
    public static IEnumerable<string> Split(string? text)
    {
        var lines = Hl7Parser.SplitLines(text);
        var current = new List<string>();

        foreach (string line in lines)
        {
            string name = line.Length >= 3 ? line[..3] : line;
            switch (name)
            {
                case "FHS" or "BHS" or "BTS" or "FTS":
                    if (current.Count > 0) { yield return Join(current); current.Clear(); }
                    continue;
                case "MSH":
                    if (current.Count > 0) { yield return Join(current); current.Clear(); }
                    break;
                default:
                    if (current.Count == 0)
                        throw new Hl7ParseException("Found a segment before the first MSH segment.");
                    break;
            }
            current.Add(line);
        }
        if (current.Count > 0) yield return Join(current);
    }

    private static string Join(List<string> lines) => string.Join(Hl7Parser.SegmentTerminator, lines) + Hl7Parser.SegmentTerminator;
}
