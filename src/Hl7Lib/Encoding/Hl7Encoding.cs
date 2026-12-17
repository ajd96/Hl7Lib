using System.Globalization;
using System.Text;

namespace Hl7Lib;

/// <summary>
/// The delimiter characters used by one HL7 v2 message, as declared in MSH-1 and MSH-2,
/// plus escaping and unescaping of data values.
/// </summary>
public sealed class Hl7Encoding : IEquatable<Hl7Encoding>
{
    /// <summary>The standard delimiters: <c>|^~\&amp;</c>.</summary>
    public static Hl7Encoding Default { get; } = new('|', '^', '~', '\\', '&');

    public Hl7Encoding(char fieldSeparator, char componentSeparator, char repetitionSeparator,
        char escapeCharacter, char subComponentSeparator, char? truncationCharacter = null)
    {
        char[] all = truncationCharacter is { } t
            ? [fieldSeparator, componentSeparator, repetitionSeparator, escapeCharacter, subComponentSeparator, t]
            : [fieldSeparator, componentSeparator, repetitionSeparator, escapeCharacter, subComponentSeparator];

        if (all.Distinct().Count() != all.Length)
            throw new Hl7ParseException("HL7 delimiter characters must all be different.");
        if (all.Any(c => c is '\r' or '\n' || char.IsLetterOrDigit(c) || char.IsWhiteSpace(c)))
            throw new Hl7ParseException("HL7 delimiter characters cannot be letters, digits, white space or line breaks.");

        FieldSeparator = fieldSeparator;
        ComponentSeparator = componentSeparator;
        RepetitionSeparator = repetitionSeparator;
        EscapeCharacter = escapeCharacter;
        SubComponentSeparator = subComponentSeparator;
        TruncationCharacter = truncationCharacter;
    }

    public char FieldSeparator { get; }
    public char ComponentSeparator { get; }
    public char RepetitionSeparator { get; }
    public char EscapeCharacter { get; }
    public char SubComponentSeparator { get; }

    /// <summary>The v2.7+ truncation character (usually <c>#</c>), when the message declares one.</summary>
    public char? TruncationCharacter { get; }

    /// <summary>The MSH-2 value, e.g. <c>^~\&amp;</c>.</summary>
    public string EncodingCharacters =>
        string.Concat(ComponentSeparator, RepetitionSeparator, EscapeCharacter, SubComponentSeparator)
        + (TruncationCharacter is { } t ? t.ToString() : string.Empty);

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
        string enc = end < 0 ? segment[4..] : segment[4..end];
        if (enc.Length is < 4 or > 5)
            throw new Hl7ParseException(
                $"MSH-2 must contain 4 or 5 encoding characters but contains {enc.Length}.");

        return new Hl7Encoding(field, enc[0], enc[1], enc[2], enc[3], enc.Length == 5 ? enc[4] : null);
    }

    /// <summary>Escapes delimiter characters and line breaks in plain text so it can be stored in a message.</summary>
    public string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (!NeedsEscaping(value)) return value;

        var sb = new StringBuilder(value.Length + 16);
        foreach (char c in value)
        {
            if (c == EscapeCharacter) Append(sb, "E");
            else if (c == FieldSeparator) Append(sb, "F");
            else if (c == ComponentSeparator) Append(sb, "S");
            else if (c == SubComponentSeparator) Append(sb, "T");
            else if (c == RepetitionSeparator) Append(sb, "R");
            else if (TruncationCharacter == c) Append(sb, "P");
            else if (c == '\r') Append(sb, "X0D");
            else if (c == '\n') Append(sb, "X0A");
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Converts escape sequences back to plain text. Sequences this library does not interpret
    /// (formatting such as <c>\.br\</c>, character set changes, <c>\Z..\</c>) are kept as they are, and so are
    /// <c>\Xhh\</c> sequences that would produce control characters other than CR, LF and tab.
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

            string code = value[(i + 1)..close];
            string? decoded = code switch
            {
                "F" => FieldSeparator.ToString(),
                "S" => ComponentSeparator.ToString(),
                "T" => SubComponentSeparator.ToString(),
                "R" => RepetitionSeparator.ToString(),
                "E" => EscapeCharacter.ToString(),
                "P" when TruncationCharacter is { } t => t.ToString(),
                _ when code.Length > 1 && code[0] == 'X' => DecodeHex(code[1..]),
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

    private bool NeedsEscaping(string value)
    {
        foreach (char c in value)
        {
            if (c == EscapeCharacter || c == FieldSeparator || c == ComponentSeparator ||
                c == SubComponentSeparator || c == RepetitionSeparator || c == TruncationCharacter ||
                c is '\r' or '\n')
                return true;
        }
        return false;
    }

    private void Append(StringBuilder sb, string code) =>
        sb.Append(EscapeCharacter).Append(code).Append(EscapeCharacter);

    private static string? DecodeHex(string hex)
    {
        if (hex.Length == 0 || hex.Length % 2 != 0) return null;
        var bytes = new byte[hex.Length / 2];
        for (int b = 0; b < bytes.Length; b++)
        {
            if (!byte.TryParse(hex.AsSpan(b * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[b]))
                return null;
        }
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            text = System.Text.Encoding.Latin1.GetString(bytes);
        }

        // Only CR, LF and tab are decoded among control characters. Others (NUL, ESC...) could upset logs,
        // terminals or downstream systems, so those sequences are left as they are, still escaped.
        foreach (char c in text)
        {
            if (char.IsControl(c) && c is not ('\r' or '\n' or '\t')) return null;
        }
        return text;
    }

    public bool Equals(Hl7Encoding? other) =>
        other is not null && FieldSeparator == other.FieldSeparator && EncodingCharacters == other.EncodingCharacters;

    public override bool Equals(object? obj) => Equals(obj as Hl7Encoding);

    public override int GetHashCode() => HashCode.Combine(FieldSeparator, EncodingCharacters);

    public override string ToString() => FieldSeparator + EncodingCharacters;
}
