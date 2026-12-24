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

        var encoding = Hl7Encoding.FromHeaderSegment(first).WithCharset(Hl7Charset.DeclaredIn(first));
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
    /// <exception cref="Hl7ParseException">
    /// A message is not well formed, or a batch trailer gives another number of messages than there are (some may be missing).
    /// To read the messages anyway, parse each result of <see cref="Hl7BatchSplitter.Split(string?)"/>.
    /// </exception>
    public static IReadOnlyList<Hl7Message> ParseMany(string text)
    {
        var messages = Hl7BatchSplitter.Split(text).Select(Parse).ToList();
        return Hl7BatchSplitter.TotalsProblem([text]) is { } problem ? throw new Hl7ParseException(problem) : messages;
    }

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
                var line = FirstLine(_rest, out int used);
                _rest = _rest[used..];
                if (line.IsWhiteSpace()) continue;
                Current = line;
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// The first line, without its MLLP framing, of a text or of bytes that are not decoded yet: both must be split in the same
    /// places, or a message would be read in the character set of the one before it. A message that starts in the middle of a
    /// line, because its sender leaves out the carriage return that MLLP puts between messages, starts a new line. Otherwise it
    /// would become part of the message before it, which can be about another patient.
    /// </summary>
    /// <param name="text">The text or bytes.</param>
    /// <param name="used">Where the next line starts.</param>
    internal static ReadOnlySpan<T> FirstLine<T>(ReadOnlySpan<T> text, out int used)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        T start = T.CreateTruncating((ushort)MllpStart), end = T.CreateTruncating((ushort)MllpEnd);
        T cr = T.CreateTruncating((ushort)'\r'), lf = T.CreateTruncating((ushort)'\n');
        int first = text.IndexOfAnyExcept(start, end), stop = text.Length;
        used = text.Length;
        if (first < 0) return default;
        for (int from = first; text[from..].IndexOfAny([cr, lf, start, end]) is >= 0 and var i;)
        {
            stop = from + i;
            if (text[stop] == cr || text[stop] == lf)
            {
                used = stop + 1;
                break;
            }
            int after = text[stop..].IndexOfAnyExcept(start, end);
            if (after < 0) break;
            from = stop + after;
            if (StartsMessage(text[from..]))
            {
                used = stop;
                break;
            }
            stop = text.Length;
        }
        var line = text[first..stop];
        return line[..(line.LastIndexOfAnyExcept(start, end) + 1)];
    }

    /// <summary>True for MSH, FHS and BHS.</summary>
    private static bool StartsMessage<T>(ReadOnlySpan<T> line)
        where T : unmanaged, System.Numerics.IBinaryInteger<T> =>
        line.Length >= 3 && (At(line, 0), At(line, 1), At(line, 2)) is ('M', 'S', 'H') or ('F', 'H', 'S') or ('B', 'H', 'S');

    private static char At<T>(ReadOnlySpan<T> line, int index)
        where T : unmanaged, System.Numerics.IBinaryInteger<T> => (char)ushort.CreateTruncating(line[index]);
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
    /// Compares the totals in the batch trailers (BTS-1 messages, FTS-1 batches) with what is there. Returns the first
    /// difference, or null. Totals that are missing or not numbers are not checked.
    /// </summary>
    /// <param name="pieces">The text, in order, with null for each piece that could not be decoded: at most one message.</param>
    internal static string? TotalsProblem(IEnumerable<string?> pieces)
    {
        // Lowest and highest possible counts: an unreadable piece may be a message or a batch segment.
        (long Min, long Max) messages = default, batches = default;
        foreach (string? piece in pieces)
        {
            if (piece is null)
            {
                messages.Max++;
                batches.Max++;
                continue;
            }
            foreach (var line in new Hl7Parser.LineEnumerator(piece))
            {
                if (line.StartsWith("MSH"))
                {
                    messages = (messages.Min + 1, messages.Max + 1);
                }
                else if (line.StartsWith("BHS"))
                {
                    messages = default;
                    batches = (batches.Min + 1, batches.Max + 1);
                }
                else if (line.StartsWith("BTS"))
                {
                    if (Total(line) is { } total && (total < messages.Min || total > messages.Max))
                        return $"The batch trailer (BTS-1) says the batch holds {total} message(s), but {messages.Min} were found. Some may be missing.";
                    messages = default;
                }
                else if (line.StartsWith("FHS"))
                {
                    messages = batches = default;
                }
                else if (line.StartsWith("FTS"))
                {
                    // Without BHS segments the messages count as one batch.
                    if (Total(line) is { } total && batches.Min > 0 && (total < batches.Min || total > batches.Max))
                        return $"The file trailer (FTS-1) says the file holds {total} batch(es), but {batches.Min} were found. Some may be missing.";
                    batches = default;
                }
            }
        }
        return null;

        static long? Total(ReadOnlySpan<char> line) =>
            line.Length > 4 && long.TryParse(RawText.Part(line, line[3], 2).Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out long n) ? n : null;
    }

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
