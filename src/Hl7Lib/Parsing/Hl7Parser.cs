namespace Hl7Lib;

/// <summary>Turns HL7 text into <see cref="Hl7Message"/> objects.</summary>
public static class Hl7Parser
{
    /// <summary>The standard segment terminator: carriage return.</summary>
    public const string SegmentTerminator = "\r";

    /// <summary>
    /// The most delimiters (fields, repetitions, components and sub-components together) accepted in one message:
    /// 1 million. Real messages have thousands; the limit stops a small hostile message, made of almost nothing but
    /// delimiters, from using many times its own size in memory. Segments, and fields in one segment, are limited to
    /// <see cref="Hl7Path.MaxIndex"/>.
    /// </summary>
    public const int MaxDelimiters = 1_000_000;

    /// <summary>MLLP puts this before each message sent over a network.</summary>
    internal const char MllpStart = '\x0B';

    /// <summary>MLLP puts this, then a carriage return, after each message.</summary>
    internal const char MllpEnd = '\x1C';
    private static readonly char[] MllpChars = [MllpStart, MllpEnd];

    /// <summary>Parses exactly one message.</summary>
    public static Hl7Message Parse(string text)
    {
        var lines = SplitLines(text, Hl7Path.MaxIndex);
        if (lines.Count == 0) throw new Hl7ParseException("The message is empty.");

        string first = lines[0];
        if (!first.StartsWith("MSH", StringComparison.Ordinal))
        {
            if (first.StartsWith("FHS", StringComparison.Ordinal) || first.StartsWith("BHS", StringComparison.Ordinal))
                throw new Hl7ParseException("The text is a batch file. Use Hl7Parser.ParseMany or Hl7BatchSplitter to read it.");
            throw new Hl7ParseException("A message must start with an MSH segment.");
        }

        var encoding = Hl7Encoding.FromHeaderSegment(first);
        var span = text.AsSpan();
        long delimiters = (long)span.Count(encoding.FieldSeparator) + span.Count(encoding.RepetitionSeparator)
            + span.Count(encoding.ComponentSeparator) + span.Count(encoding.SubComponentSeparator);
        if (delimiters > MaxDelimiters) throw new Hl7ParseException($"The message has more than {MaxDelimiters:N0} delimiters.");

        var segments = new List<Hl7Segment>(lines.Count);
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0 && lines[i].StartsWith("MSH", StringComparison.Ordinal))
                throw new Hl7ParseException("The text contains more than one message. Use Hl7Parser.ParseMany to read it.");
            if (Hl7Segment.IsBatchName(lines[i][..Math.Min(3, lines[i].Length)]))
                throw new Hl7ParseException("The text contains batch file segments (FHS, BHS, BTS or FTS). Use Hl7Parser.ParseMany to read it.");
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
    /// <exception cref="Hl7ParseException">There are more than <paramref name="maxLines"/> lines.</exception>
    internal static List<string> SplitLines(string? text, int maxLines = int.MaxValue)
    {
        var result = new List<string>();
        foreach (var line in new LineEnumerator(text))
        {
            if (result.Count == maxLines) throw new Hl7ParseException($"The message has more than {maxLines:N0} segments.");
            result.Add(line.ToString());
        }
        return result;
    }

    /// <summary>Walks the segment lines of a text without copying them.</summary>
    internal ref struct LineEnumerator
    {
        private ReadOnlySpan<char> _rest;

        public LineEnumerator(string? text)
        {
            _rest = text.AsSpan();
            if (_rest.Length > 0 && _rest[0] == '\uFEFF') _rest = _rest[1..];
            Current = default;
        }

        public ReadOnlySpan<char> Current { get; private set; }

        public readonly LineEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            while (_rest.Length > 0)
            {
                int end = _rest.IndexOfAny('\r', '\n');
                var line = (end < 0 ? _rest : _rest[..end]).Trim(MllpChars);
                _rest = end < 0 ? default : _rest[(end + 1)..];
                if (line.IsWhiteSpace()) continue;
                Current = line;
                return true;
            }
            return false;
        }
    }
}

/// <summary>Splits text holding several messages (optionally wrapped in FHS/BHS ... BTS/FTS) into single messages.</summary>
public static class Hl7BatchSplitter
{
    /// <summary>The most messages accepted in one text or file: 250,000. Split larger batches into several files.</summary>
    public const int MaxMessages = 250_000;

    /// <summary>Returns the text of each message, with segments separated by carriage returns.</summary>
    /// <exception cref="Hl7ParseException">A segment comes before the first MSH, or there are too many messages.</exception>
    public static IEnumerable<string> Split(string? text) => Split(text, keepStrayText: false);

    /// <summary>
    /// With <paramref name="keepStrayText"/>, segments that belong to no message are returned as an item of their own,
    /// which does not parse, instead of making the whole text unreadable.
    /// </summary>
    internal static List<string> Split(string? text, bool keepStrayText)
    {
        var messages = new List<string>();
        var current = new System.Text.StringBuilder();

        foreach (var line in new Hl7Parser.LineEnumerator(text))
        {
            string name = line[..Math.Min(3, line.Length)].ToString();
            bool envelope = Hl7Segment.IsBatchName(name);
            if (envelope || name == "MSH")
            {
                Flush();
                if (envelope) continue;
            }
            else if (current.Length == 0 && !keepStrayText)
            {
                throw new Hl7ParseException("Found a segment before the first MSH segment.");
            }
            current.Append(line).Append('\r');
        }
        Flush();
        return messages;

        void Flush()
        {
            if (current.Length == 0) return;
            if (messages.Count == MaxMessages) throw new Hl7ParseException($"The text holds more than {MaxMessages:N0} messages.");
            messages.Add(current.ToString());
            current.Clear();
        }
    }
}
