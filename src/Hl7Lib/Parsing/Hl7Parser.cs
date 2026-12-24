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
            // A line of free text can start with the same letters. It is not a segment, and is reported as that below.
            bool isText = lines[i].Length > 3 && lines[i][3] != encoding.FieldSeparator && BoundaryName(lines[i].AsSpan()) is null;
            if (i > 0 && !isText && lines[i].StartsWith("MSH", StringComparison.Ordinal))
                throw new Hl7ParseException("The text contains more than one message. Use Hl7Parser.ParseMany to read it.");
            if (!isText && Hl7Segment.IsBatchName(lines[i].AsSpan(0, Math.Min(3, lines[i].Length))))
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
        var messages = Hl7BatchSplitter.Split(text, keepStrayText: false).ConvertAll(m => Parse(m.ToString()));
        return Hl7BatchSplitter.TotalsProblem([text]) is { } problem ? throw new Hl7ParseException(problem) : messages;
    }

    /// <summary>Splits text into segment lines, accepting CR, LF and CRLF, and dropping blank lines and MLLP framing.</summary>
    /// <exception cref="Hl7ParseException">There are more than <paramref name="maxLines"/> lines.</exception>
    internal static List<string> SplitLines(string? text, int maxLines = int.MaxValue)
    {
        var result = new List<string>(8);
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
        private readonly ReadOnlySpan<char> _text;
        private ReadOnlySpan<char> _rest;

        public LineEnumerator(string? text)
        {
            _text = _rest = text.AsSpan();
            Current = default;
        }

        public ReadOnlySpan<char> Current { get; private set; }

        /// <summary>Where the current line starts in the text.</summary>
        public readonly int Start => _text.Overlaps(Current, out int start) ? start : 0;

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
    /// The first line, without its MLLP framing or byte-order mark, of a text or of bytes that are not decoded yet: both must be
    /// split in the same places, or a message would be read in the character set of the one before it. A byte-order mark can also
    /// come later than the start, when files that have one were joined together. A message that starts in the middle of a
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
        first += ByteOrderMarkLength(text[first..]);
        bool isBatch = BoundaryName(text[first..]) is not (null or "MSH"); // once: a trailer is read up to its end for this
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
            var next = text[(from + ByteOrderMarkLength(text[from..]))..];
            // A single start character is also the line break of some word processors: a name with nothing after it is text then.
            bool isText = after == 1 && text[stop] == start && next.Length >= 3 && (next.Length == 3 || next[3] == cr || next[3] == lf || next[3] == start || next[3] == end);
            // A batch segment is not kept, so what follows its framing must not be taken for a part of it.
            if (isBatch || (BoundaryName(next) is not null && !isText))
            {
                used = stop;
                break;
            }
            stop = text.Length;
        }
        var line = text[first..stop];
        if (isBatch && MessageIn(line) is > 0 and var at)
        {
            used = first + at;
            line = line[..at];
        }
        return line[..(line.LastIndexOfAnyExcept(start, end) + 1)];
    }

    /// <summary>Where a message starts in a batch segment that lost the line break after it, or -1. The message would be left out with the segment.</summary>
    private static int MessageIn<T>(ReadOnlySpan<T> line)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        for (int i = 3; i < line.Length; i++)
        {
            if (StartsMessage(line, i)) return i;
        }
        return -1;
    }

    private static bool StartsMessage<T>(ReadOnlySpan<T> line, int at)
        where T : unmanaged, System.Numerics.IBinaryInteger<T> =>
        at + 8 <= line.Length && (At(line, at), At(line, at + 1), At(line, at + 2), At(line, at + 3)) is ('M', 'S', 'H', '|')
        && HasUsualDelimiters(line[(at + 4)..(at + 8)]);

    /// <summary>True if the text has <c>^~\&amp;</c> in it, which almost every header starts with.</summary>
    private static bool HasUsualDelimiters<T>(ReadOnlySpan<T> text)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        for (int i = 0; i + 4 <= text.Length; i++)
        {
            if ((At(text, i), At(text, i + 1), At(text, i + 2), At(text, i + 3)) is ('^', '~', '\\', '&')) return true;
        }
        return false;
    }

    /// <summary>The length of a byte-order mark at the start of a text or of bytes in UTF-8; 0 when there is none.</summary>
    internal static int ByteOrderMarkLength<T>(ReadOnlySpan<T> text)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        if (typeof(T) != typeof(byte)) return text.Length > 0 && At(text, 0) == '\uFEFF' ? 1 : 0;
        return text.Length >= 3 && (At(text, 0), At(text, 1), At(text, 2)) is ('\xEF', '\xBB', '\xBF') ? 3 : 0;
    }

    /// <summary>
    /// <c>MSH</c> for a line that starts a message; <c>FHS</c>, <c>BHS</c>, <c>BTS</c> or <c>FTS</c> for one that belongs to a
    /// batch file; otherwise null. The three letters alone do not decide it. Free text can hold line breaks that its sender did
    /// not escape, and a line of it can start with "BTS guideline" or "MSH level": if that ended the message, the rest of the text
    /// would be lost, and the message would look complete. A header with a damaged start is still one if it has the usual
    /// delimiters, so that it does not take the message before it along.
    /// </summary>
    /// <param name="line">The line, or everything from the start of it.</param>
    internal static string? BoundaryName<T>(ReadOnlySpan<T> line)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        if (line.Length < 3) return null;
        string? name = (At(line, 0), At(line, 1), At(line, 2)) switch
        {
            ('M', 'S', 'H') => "MSH",
            ('F', 'H', 'S') => "FHS",
            ('B', 'H', 'S') => "BHS",
            ('B', 'T', 'S') => "BTS",
            ('F', 'T', 'S') => "FTS",
            _ => null,
        };
        if (name is null || IsEnd(line, 3)) return name;
        if (name is "BTS" or "FTS") return IsTrailer(line, name == "BTS" ? 3 : 2) ? name : null;
        if (At(line, 3) == '|')
        {
            // An MSH segment that is no header after all fails as a message of its own. The others are left out, so they must be right.
            return name == "MSH" || IsEnd(line, 4) || (At(line, 4) != '|' && CanBeDelimiter(line, 4)) ? name : null;
        }
        // Another field separator, or text: a header goes on with its other delimiters.
        int next = 3;
        while (next < 8 && next < line.Length && CanBeDelimiter(line, next)) next++;
        return next == 8 || HasUsualDelimiters(line[3..Math.Min(line.Length, 9)]) ? name : null;

        static bool IsEnd(ReadOnlySpan<T> line, int index) => index >= line.Length || At(line, index) is '\r' or '\n' or MllpStart or MllpEnd;

        // A trailer has a number, a comment and, in a batch, totals. "BTS|||F" is the last line of a text and the rest of its segment,
        // and "BTS." the end of a sentence. With another separator than |, which hardly any sender uses, it must have the number.
        static bool IsTrailer(ReadOnlySpan<T> line, int fields)
        {
            char separator = At(line, 3);
            if (!CanBeDelimiter(line, 3) || ".,:;-/()?'\"+=_".Contains(separator)) return false;
            bool hasNumber = false;
            for (int i = 4, field = 1; !IsEnd(line, i) && !StartsMessage(line, i); i++)
            {
                char c = At(line, i);
                if (c == separator) field++;
                else if (c == '|' || (c != ' ' && field > fields)) return false;
                else if (c != ' ' && !char.IsAsciiDigit(c) && ((field == 1 && separator != '|') || (field == 3 && !".~^&+-".Contains(c)))) return false;
                else if (field == 1 && char.IsAsciiDigit(c)) hasNumber = true;
            }
            return hasNumber || separator == '|';
        }

        // In bytes, whatever is not ASCII may be part of any character.
        static bool CanBeDelimiter(ReadOnlySpan<T> line, int index) =>
            (typeof(T) == typeof(byte) && At(line, index) >= '\x80') || Hl7Encoding.CanBeDelimiter(At(line, index));
    }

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
    public static IEnumerable<string> Split(string? text) => Split(text, keepStrayText: false).ConvertAll(m => m.ToString());

    /// <summary>
    /// Compares the totals in the batch trailers (BTS-1 messages, FTS-1 batches) with what is there. Returns the first
    /// difference, or null. Totals that are missing or not numbers are not checked.
    /// </summary>
    /// <param name="pieces">The text, in order, with null for each piece that could not be decoded: at most one message.</param>
    internal static string? TotalsProblem(IReadOnlyList<string?> pieces)
    {
        // Only a trailer can hold a wrong total, and most text has none.
        if (!pieces.Any(p => p is not null && (p.Contains("BTS", StringComparison.Ordinal) || p.Contains("FTS", StringComparison.Ordinal)))) return null;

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
                string? name = Hl7Parser.BoundaryName(line);
                if (name == "MSH")
                {
                    messages = (messages.Min + 1, messages.Max + 1);
                }
                else if (name == "BHS")
                {
                    messages = default;
                    batches = (batches.Min + 1, batches.Max + 1);
                }
                else if (name == "BTS")
                {
                    if (Total(line) is { } total && (total < messages.Min || total > messages.Max))
                        return $"The batch trailer (BTS-1) says the batch holds {total} message(s), but {messages.Min} were found. Some may be missing.";
                    messages = default;
                }
                else if (name == "FHS")
                {
                    messages = batches = default;
                }
                else if (name == "FTS")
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
    internal static List<ReadOnlyMemory<char>> Split(string? text, bool keepStrayText)
    {
        var messages = new List<ReadOnlyMemory<char>>();
        if (text is null) return messages;

        // The segments of the current message. While each one ends in a carriage return and follows straight on the one before,
        // they are text[start..end]; anything else, such as line feeds or framing, has to be put together in the builder.
        var current = new System.Text.StringBuilder();
        int start = 0, end = 0;

        for (var lines = new Hl7Parser.LineEnumerator(text); lines.MoveNext();)
        {
            var line = lines.Current;
            string? boundary = Hl7Parser.BoundaryName(line);
            if (boundary is not null)
            {
                Flush();
                if (boundary != "MSH") continue; // a batch segment
            }
            else if (current.Length == 0 && start == end && !keepStrayText)
            {
                throw new Hl7ParseException("Found a segment before the first MSH segment.");
            }

            int lineStart = lines.Start, lineEnd = lineStart + line.Length;
            if (current.Length == 0 && (start == end || lineStart == end) && lineEnd < text.Length && text[lineEnd] == '\r')
            {
                if (start == end) start = lineStart;
                end = lineEnd + 1;
                continue;
            }
            current.Append(text, start, end - start).Append(line).Append('\r');
            start = end = 0;
        }
        Flush();
        return messages;

        void Flush()
        {
            if (current.Length == 0 && start == end) return;
            if (messages.Count == MaxMessages) throw new Hl7ParseException($"The text holds more than {MaxMessages:N0} messages.");
            messages.Add(current.Length > 0 ? current.ToString().AsMemory() : text.AsMemory(start, end - start));
            current.Clear();
            start = end = 0;
        }
    }
}
