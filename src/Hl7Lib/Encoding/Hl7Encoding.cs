using System.Buffers;
using System.Text;

namespace Hl7Lib;

/// <summary>
/// The delimiter characters used by one HL7 v2 message, as declared in MSH-1 and MSH-2,
/// plus escaping and unescaping of data values.
/// </summary>
public sealed partial class Hl7Encoding : IEquatable<Hl7Encoding>
{
    /// <summary>The standard delimiters: <c>|^~\&amp;</c>.</summary>
    public static Hl7Encoding Default { get; } = new('|', '^', '~', '\\', '&');

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    public Hl7Encoding(char fieldSeparator, char componentSeparator, char repetitionSeparator,
        char escapeCharacter, char subComponentSeparator, char? truncationCharacter = null)
    {
        char[] all = truncationCharacter is { } t
            ? [fieldSeparator, componentSeparator, repetitionSeparator, escapeCharacter, subComponentSeparator, t]
            : [fieldSeparator, componentSeparator, repetitionSeparator, escapeCharacter, subComponentSeparator];

        if (all.Distinct().Count() != all.Length)
            throw new Hl7ParseException("HL7 delimiter characters must all be different.");
        if (!all.All(CanBeDelimiter))
            throw new Hl7ParseException("HL7 delimiter characters cannot be letters, digits, white space or control characters.");

        FieldSeparator = fieldSeparator;
        ComponentSeparator = componentSeparator;
        RepetitionSeparator = repetitionSeparator;
        EscapeCharacter = escapeCharacter;
        SubComponentSeparator = subComponentSeparator;
        TruncationCharacter = truncationCharacter;
        EncodingCharacters = string.Concat([componentSeparator, repetitionSeparator, escapeCharacter, subComponentSeparator])
            + (truncationCharacter is { } p ? p.ToString() : string.Empty);
        _toEscape = SearchValues.Create([.. all, '\r', '\n', Hl7Parser.MllpStart, Hl7Parser.MllpEnd, Hl7Charset.Esc]);
    }

    /// <summary>The characters that <see cref="Escape"/> does not leave as they are.</summary>
    private readonly SearchValues<char> _toEscape;

    internal static bool CanBeDelimiter(char c) => !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c) && !char.IsControl(c) && !char.IsSurrogate(c);

    public char FieldSeparator { get; }
    public char ComponentSeparator { get; }
    public char RepetitionSeparator { get; }
    public char EscapeCharacter { get; }
    public char SubComponentSeparator { get; }

    /// <summary>The v2.7+ truncation character (usually <c>#</c>), when the message declares one.</summary>
    public char? TruncationCharacter { get; }

    /// <summary>The MSH-2 value, e.g. <c>^~\&amp;</c>.</summary>
    public string EncodingCharacters { get; }

    /// <summary>The character set the message declares, which <c>\Xhh\</c> sequences are written in; empty when it has none.</summary>
    private string _charset = string.Empty;

    /// <summary>The encoding for it, or UTF-8 if it has none; looked up when first needed.</summary>
    private Encoding? _hexCharset;

    internal Hl7Encoding WithCharset(string charset)
    {
        if (charset.Length == 0) return this;
        var copy = (Hl7Encoding)MemberwiseClone();
        copy._charset = charset;
        copy._hexCharset = null;
        return copy;
    }

    /// <summary>
    /// True when MSH-18 no longer names the character set the message was read in, so the bytes in its <c>\Xhh\</c> sequences
    /// would mean something else to whoever reads it next.
    /// </summary>
    internal bool IsCharsetChanged(string declared) =>
        declared != _charset && Hl7Charset.Find(_charset) is { } old && Hl7Charset.Find(declared)?.CodePage != old.CodePage;

    /// <summary>A segment with the characters that <c>\Xhh\</c> sequences stand for in place of those that are not ASCII.</summary>
    internal string WithoutCharsetBytes(string segment)
    {
        if (!segment.Contains(EscapeCharacter + "X", StringComparison.Ordinal)) return segment;
        var sb = new StringBuilder(segment.Length);
        var rest = segment.AsSpan();
        while (rest.IndexOf(EscapeCharacter) is >= 0 and var i)
        {
            sb.Append(rest[..i]);
            rest = rest[i..];
            string? decoded = DecodeHexSequences(rest, out int length);
            if (length == 0)
            {
                // A sequence ends before the next delimiter: without its closing character it is only text.
                length = rest[1..].IndexOfAny([EscapeCharacter, FieldSeparator, ComponentSeparator, RepetitionSeparator, SubComponentSeparator]) + 2;
                if (length < 2 || rest[length - 1] != EscapeCharacter) length = 1;
            }
            if (decoded is not null && !Ascii.IsValid(decoded)) sb.Append(Escape(decoded));
            else sb.Append(rest[..length]);
            rest = rest[length..];
        }
        return sb.Append(rest).ToString();
    }

    /// <summary>
    /// Reads the delimiters from the start of an MSH, FHS or BHS segment.
    /// </summary>
    public static Hl7Encoding FromHeaderSegment(string segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (segment.Length < 8)
            throw new Hl7ParseException("Header segment is too short to contain the HL7 delimiters.");

        char field = segment[3];
        int end = segment.IndexOf(field, 4);
        var enc = end < 0 ? segment.AsSpan(4) : segment.AsSpan(4, end - 4);
        if (field == Default.FieldSeparator && enc.SequenceEqual(Default.EncodingCharacters)) return Default;
        if (enc.Length is < 4 or > 5)
            throw new Hl7ParseException(
                $"MSH-2 must contain 4 or 5 encoding characters but contains {enc.Length}.");

        return new Hl7Encoding(field, enc[0], enc[1], enc[2], enc[3], enc.Length == 5 ? enc[4] : null);
    }

    /// <summary>
    /// Escapes delimiter characters, line breaks, MLLP framing characters and ESC in plain text so it can be stored in a
    /// message. ESC becomes <c>\X1B\</c>, which <see cref="Unescape"/> leaves as it is, for safety.
    /// <para>
    /// The sequences <see cref="Unescape"/> leaves in place are left in place here too, so text can be read, changed and set
    /// again without breaking them: formatting (<c>\.br\</c>, <c>\H\</c>, <c>\N\</c>...), character set changes (<c>\C..\</c>,
    /// <c>\M..\</c>) and undecodable <c>\Xhh\</c>. Text that happens to contain one, such as the folder <c>\H\</c> in a path, is
    /// therefore read by receivers as that sequence. Local <c>\Z..\</c> sequences are escaped: set those as encoded text.
    /// </para>
    /// </summary>
    public string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.AsSpan().IndexOfAny(_toEscape) < 0) return value;

        var sb = new StringBuilder(value.Length + 16);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == EscapeCharacter)
            {
                int length = KeptSequenceLength(value.AsSpan(i));
                if (length == 0)
                {
                    Append(sb, "E");
                }
                else
                {
                    sb.Append(value, i, length);
                    i += length - 1;
                }
            }
            else if (c == FieldSeparator) Append(sb, "F");
            else if (c == ComponentSeparator) Append(sb, "S");
            else if (c == SubComponentSeparator) Append(sb, "T");
            else if (c == RepetitionSeparator) Append(sb, "R");
            else if (TruncationCharacter == c) Append(sb, "P");
            else if (c == '\r') Append(sb, "X0D");
            else if (c == '\n') Append(sb, "X0A");
            else if (c == Hl7Parser.MllpStart) Append(sb, "X0B");
            else if (c == Hl7Parser.MllpEnd) Append(sb, "X1C");
            else if (c == Hl7Charset.Esc) Append(sb, "X1B");
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Converts escape sequences back to plain text. Sequences this library does not interpret
    /// (formatting such as <c>\.br\</c>, character set changes, <c>\Z..\</c>) are kept as they are, and so are
    /// <c>\Xhh\</c> sequences that would produce control characters other than CR, LF, tab and the two
    /// MLLP framing characters, which <see cref="Escape"/> writes that way.
    /// </summary>
    public string Unescape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.IndexOf(EscapeCharacter) < 0) return value;

        var sb = new StringBuilder(value.Length);
        int i = 0;
        while (i < value.Length)
        {
            char c = value[i];
            int close = c == EscapeCharacter ? value.IndexOf(EscapeCharacter, i + 1) : -1;
            if (close < 0)
            {
                sb.Append(c);
                i++;
                continue;
            }

            if (DecodeHexSequences(value.AsSpan(i), out int length) is { } characters)
            {
                sb.Append(characters);
                i += length;
                continue;
            }

            var code = value.AsSpan(i + 1, close - i - 1);
            string? decoded = code switch
            {
                "F" => FieldSeparator.ToString(),
                "S" => ComponentSeparator.ToString(),
                "T" => SubComponentSeparator.ToString(),
                "R" => RepetitionSeparator.ToString(),
                "E" => EscapeCharacter.ToString(),
                "P" when TruncationCharacter is { } t => t.ToString(),
                _ => null,
            };

            if (decoded is null)
            {
                sb.Append(value, i, close - i + 1); // keep unknown sequence untouched
            }
            else
            {
                sb.Append(decoded);
            }
            i = close + 1;
        }
        return sb.ToString();
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(\.(sp|br|fi|nf|in|ti|sk|ce)[+-]?[0-9]{0,4}|H|N|C[0-9A-Fa-f]{4}|M[0-9A-Fa-f]{4}([0-9A-Fa-f]{2})?|X([0-9A-Fa-f]{2})+)\z")]
    private static partial System.Text.RegularExpressions.Regex KeptSequence();

    /// <summary>The length of the sequence at the start of the text if it is one that <see cref="Unescape"/> leaves in place, or 0.</summary>
    private int KeptSequenceLength(ReadOnlySpan<char> text)
    {
        int close = text[1..].IndexOf(EscapeCharacter) + 1;
        if (close < 2 || !KeptSequence().IsMatch(text[1..close])) return 0;
        // A message can declare + or . as a delimiter, which must not get in unescaped.
        if (text[1..close].IndexOfAny([FieldSeparator, ComponentSeparator, RepetitionSeparator, SubComponentSeparator, TruncationCharacter ?? FieldSeparator]) >= 0) return 0;
        return DecodeHexSequences(text, out _) is not null ? 0 : close + 1;
    }

    private void Append(StringBuilder sb, string code) =>
        sb.Append(EscapeCharacter).Append(code).Append(EscapeCharacter);

    /// <summary>A character takes at most this many bytes in every supported character set.</summary>
    private const int MaxBytesPerCharacter = 4;

    /// <summary>
    /// The characters that the <c>\Xhh\</c> sequence at the start of a text stands for, or null when it is not one, or is to be
    /// left as it is. A sender may write a character of several bytes as one sequence for each (<c>\XC3\\XBC\</c>). Only together
    /// do they give the right character, so the sequences that follow directly are added when the first alone gives none.
    /// </summary>
    /// <param name="text">The text, from the escape character.</param>
    /// <param name="length">How much of the text that is; 0 when there is no such sequence.</param>
    private string? DecodeHexSequences(ReadOnlySpan<char> text, out int length)
    {
        length = HexSequenceLength(text);
        if (length == 0) return null;
        // The bytes are in the message's character set. Without one, senders use UTF-8 or Latin-1.
        var encoding = _hexCharset ??= Hl7Charset.Find(_charset) ?? StrictUtf8;
        byte[] first = Convert.FromHexString(text[2..(length - 1)]), bytes = first;
        for (int end = length, count = 1; ; count++)
        {
            if (Hl7Charset.DecodeOrNull(encoding, bytes) is { } decoded)
            {
                if (HasUnsafeControl(decoded)) return null;
                length = end;
                return decoded;
            }
            if (count == MaxBytesPerCharacter || HexSequenceLength(text[end..]) is not (> 0 and var next)) break;
            bytes = [.. bytes, .. Convert.FromHexString(text[(end + 2)..(end + next - 1)])];
            end += next;
        }
        if (encoding.CodePage != StrictUtf8.CodePage) return null;
        string latin1 = System.Text.Encoding.Latin1.GetString(first);
        return HasUnsafeControl(latin1) ? null : latin1;
    }

    /// <summary>The length of the <c>\Xhh..\</c> sequence at the start of a text, with both escape characters; 0 when there is none.</summary>
    private int HexSequenceLength(ReadOnlySpan<char> text)
    {
        if (text.Length < 5 || text[0] != EscapeCharacter || text[1] != 'X') return 0;
        int end = 2;
        while (end < text.Length && char.IsAsciiHexDigit(text[end])) end++;
        return end > 2 && end % 2 == 0 && end < text.Length && text[end] == EscapeCharacter ? end + 1 : 0;
    }

    /// <summary>
    /// Only CR, LF, tab and the MLLP framing characters (which <see cref="Escape"/> produces) are decoded among control
    /// characters. Others (NUL, ESC...) could upset logs, terminals or downstream systems, so those sequences stay escaped.
    /// </summary>
    private static bool HasUnsafeControl(string text)
    {
        foreach (char c in text)
        {
            if (char.IsControl(c) && c is not ('\r' or '\n' or '\t' or Hl7Parser.MllpStart or Hl7Parser.MllpEnd)) return true;
        }
        return false;
    }

    public bool Equals(Hl7Encoding? other) =>
        other is not null && FieldSeparator == other.FieldSeparator && EncodingCharacters == other.EncodingCharacters;

    public override bool Equals(object? obj) => Equals(obj as Hl7Encoding);

    public override int GetHashCode() => HashCode.Combine(FieldSeparator, EncodingCharacters);

    public override string ToString() => FieldSeparator + EncodingCharacters;
}
