using System.Collections.Concurrent;
using System.Text;

namespace Hl7Lib;

/// <summary>
/// Converts between bytes and HL7 text using the character set each message declares in MSH-18. Conversions are strict:
/// bytes or characters that do not fit are reported as errors, never silently replaced (which would corrupt names).
/// </summary>
public static class Hl7Charset
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    /// <summary>
    /// The encoding for an MSH-18 value from HL7 table 0211 (<c>8859/1</c>, <c>UNICODE UTF-8</c>...) or a common variant
    /// (<c>ISO-8859-1</c>, <c>WINDOWS-1252</c>). Empty and <c>ASCII</c> give UTF-8, which contains ASCII.
    /// Returns null for a character set that is not supported.
    /// </summary>
    // A copy, because the caller could change what it does with characters that do not fit.
    public static Encoding? FromName(string? name) => Find(name) is { } known ? known.IsReadOnly ? known : (Encoding)known.Clone() : null;

    private static readonly ConcurrentDictionary<int, Encoding> Known = new();

    /// <summary>The same as <see cref="FromName"/>, but shared by everyone: only for use inside this library.</summary>
    internal static Encoding? Find(string? name)
    {
        // Letters and digits only, in upper case. No name below has more than 14 of them.
        Span<char> letters = stackalloc char[14];
        int length = 0;
        foreach (char c in name.AsSpan())
        {
            if (!char.IsLetterOrDigit(c)) continue;
            if (length == letters.Length) return null;
            letters[length++] = char.ToUpperInvariant(c);
        }
        ReadOnlySpan<char> key = letters[..length];
        if (key.StartsWith("ISO8859")) key = key[3..];
        int codePage = key switch
        {
            "" or "ASCII" or "USASCII" or "ISOIR6" or "UNICODE" or "UNICODEUTF8" or "UTF8" => 65001,
            "88591" or "88592" or "88593" or "88594" or "88595" or "88596" or "88597" or "88598" or "88599" => 28590 + (key[4] - '0'),
            "885915" => 28605,
            "WINDOWS1252" or "CP1252" => 1252,
            "GB180302000" or "GB18030" => 54936,
            "KSX1001" => 949,
            "BIG5" => 950,
            _ => 0,
        };
        return codePage switch
        {
            0 => null,
            65001 => StrictUtf8,
            _ => Known.GetOrAdd(codePage, static page => page == 28591 ? Strict(Encoding.Latin1)
                : CodePagesEncodingProvider.Instance.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!),
        };
    }

    /// <summary>
    /// Decodes the bytes of a file holding one or more messages. A byte-order mark wins; then <paramref name="encoding"/>
    /// if given; otherwise each message is decoded with the character set in its own MSH-18 (UTF-8 if it has none).
    /// </summary>
    /// <exception cref="Hl7ParseException">The bytes are not valid in that character set, or it is not supported.</exception>
    public static string Decode(ReadOnlySpan<byte> bytes, Encoding? encoding = null)
    {
        if (FromByteOrderMark(bytes) is { } marked) return GetString(Strict(marked), bytes[marked.Preamble.Length..], marked.WebName);
        if (encoding is not null) return GetString(Strict(encoding), bytes, encoding.WebName);

        // ISO 2022 (e.g. ISO IR87 Japanese) writes other alphabets with 7-bit bytes between escape sequences, so it looks
        // like ASCII: refuse it here, or names would come out as gibberish without any error.
        if (HasIso2022Escape(bytes)) throw Iso2022NotSupported();
        if (Ascii.IsValid(bytes)) return Encoding.ASCII.GetString(bytes);

        // Decode one message at a time: a batch can mix character sets. CR and LF never appear inside a multi-byte
        // character in any supported character set, so finding lines before decoding is safe.
        var text = new StringBuilder(bytes.Length);
        string charset = string.Empty;
        int chunkStart = 0;
        for (int lineStart = 0, used; lineStart < bytes.Length; lineStart += used)
        {
            var line = Hl7Parser.FirstLine(bytes[lineStart..], out used);
            if (Hl7Parser.BoundaryName(line) == "MSH")
            {
                text.Append(DecodeChunk(bytes[chunkStart..lineStart], charset));
                chunkStart = lineStart;
                charset = DeclaredIn(line);
            }
        }
        return text.Append(DecodeChunk(bytes[chunkStart..], charset)).ToString();
    }

    /// <summary>
    /// Decodes like <see cref="Decode"/>, but when some of the bytes do not fit, only the messages they are in are lost.
    /// Returns pieces of text, each holding whole messages, with an error in place of each piece that could not be decoded.
    /// </summary>
    internal static List<(string? Text, string? Error)> DecodePieces(ReadOnlySpan<byte> bytes, Encoding? encoding)
    {
        string wholeError;
        try
        {
            return [(Decode(bytes, encoding), null)];
        }
        catch (Hl7ParseException ex)
        {
            wholeError = ex.Message;
        }

        var marked = FromByteOrderMark(bytes);
        if (marked is not null)
        {
            bytes = bytes[marked.Preamble.Length..];
            encoding = marked;
        }
        // Lines can only be found before decoding when the encoding writes them as ASCII does (not UTF-16 or UTF-32).
        if (encoding is not null && !encoding.GetBytes("\r\nMSH").AsSpan().SequenceEqual("\r\nMSH"u8)) return [(null, wholeError)];

        var pieces = new List<(string? Text, string? Error)>();
        var good = new StringBuilder();
        string charset = string.Empty;
        int chunkStart = 0, count = 0;
        for (int lineStart = 0, used; lineStart < bytes.Length; lineStart += used)
        {
            var line = Hl7Parser.FirstLine(bytes[lineStart..], out used);
            string? boundary = Hl7Parser.BoundaryName(line);
            // Batch segments are pieces of their own, so a bad one does not take the message before it with it.
            if (boundary is not null)
            {
                if (!AddChunk(bytes[chunkStart..lineStart])) return [(null, wholeError)];
                chunkStart = lineStart;
                if (boundary == "MSH")
                {
                    charset = DeclaredIn(line);
                    count++;
                }
            }
        }
        if (!AddChunk(bytes[chunkStart..])) return [(null, wholeError)];
        if (good.Length > 0) pieces.Add((good.ToString(), null));
        return pieces;

        // False when there are too many messages and errors to report one by one.
        bool AddChunk(ReadOnlySpan<byte> chunk)
        {
            try
            {
                good.Append(encoding is null ? DecodeChunk(chunk, charset) : GetString(Strict(encoding), chunk, encoding.WebName));
            }
            catch (Hl7ParseException ex)
            {
                if (good.Length > 0) pieces.Add((good.ToString(), null));
                good.Clear();
                pieces.Add((null, ex.Message));
            }
            return count + pieces.Count <= Hl7BatchSplitter.MaxMessages;
        }
    }

    private static readonly Encoding[] WithByteOrderMark =
        [new UTF8Encoding(true), new UTF32Encoding(false, true), new UnicodeEncoding(false, true), new UnicodeEncoding(true, true)];

    private static Encoding? FromByteOrderMark(ReadOnlySpan<byte> bytes)
    {
        foreach (var candidate in WithByteOrderMark)
        {
            if (bytes.StartsWith(candidate.Preamble)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Encodes one message's text with <paramref name="encoding"/>, or by default with the character set the message
    /// declares in MSH-18 (UTF-8 if it has none), so what is written matches what the message says it is.
    /// </summary>
    /// <exception cref="Hl7Exception">The text has characters the character set cannot represent, or it is not supported.</exception>
    public static byte[] Encode(string messageText, Encoding? encoding = null)
    {
        ArgumentNullException.ThrowIfNull(messageText);
        Encoding strict;
        if (encoding is not null)
        {
            strict = Strict(encoding);
        }
        else
        {
            // Reading would refuse it, so do not write it as if all were well.
            if (HasIso2022Escape(messageText))
                throw new Hl7Exception("The message has ISO 2022 escape sequences (the ESC character), which cannot be read back by default. Set TextEncoding to write it (e.g. iso-2022-jp).");
            if (Ascii.IsValid(messageText)) return Encoding.ASCII.GetBytes(messageText);
            int end = messageText.AsSpan().IndexOfAny('\r', '\n');
            string name = messageText.StartsWith("MSH", StringComparison.Ordinal) ? DeclaredIn(messageText.AsSpan(0, end < 0 ? messageText.Length : end)) : string.Empty;
            strict = Find(name)
                ?? throw new Hl7Exception("MSH-18 declares a character set that is not supported. Set TextEncoding to choose one.");
        }
        try
        {
            if (strict.CodePage == Greek)
            {
                foreach (var (dotNet, current) in GreekCorrections) messageText = messageText.Replace(current, dotNet);
            }
            return strict.GetBytes(messageText);
        }
        catch (EncoderFallbackException)
        {
            throw new Hl7Exception("The message has characters that its character set cannot represent. Change MSH-18 (e.g. to UNICODE UTF-8) or set TextEncoding.");
        }
    }

    /// <summary>The character sets in which a delimiter byte can be part of a longer character, or a delimiter can take several bytes.</summary>
    private static readonly string[] MultiByteCharsets = ["UTF8", "GB18030", "BIG5", "KSX1001"];

    /// <summary>
    /// The character set named in MSH-18 of a header line that is still bytes. In GB 18030 and Big5 the second byte of a
    /// character can equal <c>|</c>, so counting separators in the bytes could land on the wrong field. The header is
    /// therefore read in each multi-byte character set, and the one that finds its own name in MSH-18 is right.
    /// </summary>
    private static string DeclaredIn(ReadOnlySpan<byte> mshLine)
    {
        if (!Ascii.IsValid(mshLine))
        {
            foreach (string candidate in MultiByteCharsets)
            {
                var encoding = Marking(Find(candidate)!);
                string line = encoding.GetString(mshLine);
                if (line.Contains(NotACharacter)) continue; // not this character set
                string name = DeclaredIn(line);
                if (name.Length > 0 && Find(name)?.CodePage == encoding.CodePage) return name;
            }
        }
        return DeclaredIn(Encoding.Latin1.GetString(mshLine));
    }

    /// <summary>Starts an ISO 2022 sequence, which switches character set in the middle of a text.</summary>
    internal const char Esc = '\x1B';

    /// <summary>ESC followed by a character that selects a character set.</summary>
    private static bool HasIso2022Escape(ReadOnlySpan<byte> bytes)
    {
        int i;
        while ((i = bytes.IndexOf((byte)0x1B)) >= 0)
        {
            bytes = bytes[(i + 1)..];
            if (bytes.Length > 0 && bytes[0] is >= (byte)'$' and <= (byte)'/') return true;
        }
        return false;
    }

    /// <summary>The first character set named in MSH-18 of a header line.</summary>
    internal static string DeclaredIn(ReadOnlySpan<char> mshLine)
    {
        if (mshLine.Length < 8) return string.Empty;
        var field = RawText.Part(mshLine, mshLine[3], 18); // MSH-1 is the separator itself, so MSH-18 is the 18th part
        return RawText.Part(RawText.Part(field, mshLine[5], 1), mshLine[4], 1).ToString();
    }

    private static bool HasIso2022Escape(ReadOnlySpan<char> text)
    {
        int i;
        while ((i = text.IndexOf(Esc)) >= 0)
        {
            text = text[(i + 1)..];
            if (text.Length > 0 && text[0] is >= '$' and <= '/') return true;
        }
        return false;
    }

    private static Hl7ParseException Iso2022NotSupported() =>
        new("The text uses ISO 2022 escape sequences (e.g. ISO IR87), which are not supported by default. Pass the encoding explicitly (e.g. iso-2022-jp) to read this file.");

    private static string DecodeChunk(ReadOnlySpan<byte> bytes, string charset)
    {
        // Files that were joined together: a mark counts for the message it stands before.
        if (Hl7Parser.ByteOrderMarkLength(bytes) is > 0 and var mark) return GetString(StrictUtf8, bytes[mark..], StrictUtf8.WebName);
        if (HasIso2022Escape(bytes)) throw Iso2022NotSupported();
        if (Ascii.IsValid(bytes)) return Encoding.ASCII.GetString(bytes);
        var encoding = Find(charset)
            ?? throw new Hl7ParseException("MSH-18 declares a character set that is not supported. Pass the encoding explicitly to read this file.");
        return GetString(encoding, bytes, encoding.WebName);
    }

    private static string GetString(Encoding strict, ReadOnlySpan<byte> bytes, string name)
    {
        try
        {
            return GetStringStrict(strict, bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new Hl7ParseException($"The text is not valid {name}. Correct MSH-18, or pass the encoding the sender really uses (e.g. Encoding.Latin1).");
        }
    }

    private const int Greek = 28597;

    /// <summary>.NET knows the 1987 edition of ISO 8859-7. These are its characters, and those of the current (2003) edition: quotes, euro, drachma and iota.</summary>
    private static readonly (char DotNet, char Current)[] GreekCorrections =
        [('\u02BD', '\u2018'), ('\u02BC', '\u2019'), ('\uF7C2', '\u20AC'), ('\uF7C3', '\u20AF'), ('\uF7C4', '\u037A')];

    /// <summary>
    /// Decodes with a strict encoding. For bytes that some character sets do not define, .NET gives private characters
    /// without any error, even then; here they are errors too. User-defined Big5 and Korean characters are kept.
    /// </summary>
    /// <exception cref="DecoderFallbackException">The bytes are not valid in the character set.</exception>
    internal static string GetStringStrict(Encoding strict, ReadOnlySpan<byte> bytes) =>
        Corrected(strict.GetString(bytes), strict.CodePage) ?? throw new DecoderFallbackException();

    /// <summary>
    /// Like <see cref="GetStringStrict"/>, but gives null when the bytes are not valid. An exception takes thousands of times
    /// longer than decoding a few bytes, and a hostile message could cause millions of them.
    /// </summary>
    internal static string? DecodeOrNull(Encoding strict, ReadOnlySpan<byte> bytes)
    {
        if (strict.CodePage == StrictUtf8.CodePage) return System.Text.Unicode.Utf8.IsValid(bytes) ? Encoding.UTF8.GetString(bytes) : null;
        string text = Marking(strict).GetString(bytes);
        return text.Contains(NotACharacter) ? null : Corrected(text, strict.CodePage);
    }

    /// <summary>This character never occurs in text, so it can only mean that something could not be decoded.</summary>
    private const char NotACharacter = '\uFFFF';

    private static readonly ConcurrentDictionary<int, Encoding> MarkingEncodings = new();

    /// <summary>The same encoding, but it gives <see cref="NotACharacter"/> for bytes that are not valid instead of an exception.</summary>
    private static Encoding Marking(Encoding strict) => MarkingEncodings.GetOrAdd(strict.CodePage, static (_, strict) =>
    {
        var copy = (Encoding)strict.Clone();
        copy.DecoderFallback = new DecoderReplacementFallback(NotACharacter.ToString());
        return copy;
    }, strict);

    /// <summary>The text with current characters in place of outdated ones, or null when it holds a character that stands for undefined bytes.</summary>
    private static string? Corrected(string text, int codePage)
    {
        if (codePage == Greek)
        {
            foreach (var (dotNet, current) in GreekCorrections) text = text.Replace(dotNet, current);
        }
        char firstUndefined = codePage switch
        {
            > 28591 and <= 28605 => '\uF700',
            949 or 950 => '\uF8F0',
            _ => char.MaxValue,
        };
        return firstUndefined != char.MaxValue && text.AsSpan().IndexOfAnyInRange(firstUndefined, '\uF8FF') >= 0 ? null : text;
    }

    private static Encoding Strict(Encoding encoding)
    {
        var strict = (Encoding)encoding.Clone();
        strict.DecoderFallback = DecoderFallback.ExceptionFallback;
        strict.EncoderFallback = EncoderFallback.ExceptionFallback;
        return strict;
    }
}
