using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Hl7Lib.Anonymization;

/// <summary>What the anonymiser does to one field.</summary>
public enum AnonymizeAction
{
    /// <summary>Leave the field unchanged (use it to override a default rule).</summary>
    Keep,

    /// <summary>Empty the field.</summary>
    Remove,

    /// <summary>Replace the whole field with <c>[REDACTED]</c> when it has a value (free text).</summary>
    Redact,

    /// <summary>
    /// An identifier (CX, EI, ST): the first component is replaced with a pseudonym of the same shape
    /// (digits stay digits, letters stay letters). Assigning authority and type code are kept.
    /// </summary>
    Identifier,

    /// <summary>A person's name (XPN): surname and given name become fictional names; middle names, suffixes and degrees are removed.</summary>
    Name,

    /// <summary>A staff member (XCN): ID, surname and given name are pseudonymised; the rest is kept.</summary>
    Staff,

    /// <summary>A date or date/time (DT, DTM, TS): moved by a fixed number of days, keeping its precision and time of day.</summary>
    Date,

    /// <summary>An address (XAD): street becomes fictional, postcode is cut to its district; city, state and country are kept.</summary>
    Address,

    /// <summary>A phone number or email (XTN): digits are pseudonymised, emails become <c>user…@example.invalid</c>.</summary>
    Phone,
}

/// <summary>One rule: what to do to a field in every segment with that name.</summary>
/// <param name="Segment">The segment name, e.g. <c>PID</c>.</param>
/// <param name="Field">The field number, e.g. 5 for PID-5.</param>
/// <param name="Action">What to do.</param>
public sealed record AnonymizeRule(string Segment, int Field, AnonymizeAction Action);

/// <summary>Settings for <see cref="Hl7Anonymizer"/>.</summary>
public sealed class Hl7AnonymizerOptions
{
    /// <summary>
    /// The secret for pseudonyms, at least 32 bytes. With the same key, the same value always gets the same
    /// pseudonym, across messages and runs, so records stay linked (e.g. the same MRN in PID-3 and MRG-1).
    /// Keep it secret: anyone holding it can test whether a guessed identifier produced a given pseudonym.
    /// Default null: a random key for each <see cref="Hl7Anonymizer"/>, so pseudonyms are consistent within one
    /// instance and cannot be reproduced afterwards.
    /// </summary>
    public byte[]? Key { get; set; }

    /// <summary>
    /// Days every date is moved by. Default null: a fixed offset between −365 and +365 days (never 0), derived
    /// from the key. All dates move by the same amount, so ages and intervals between events are preserved.
    /// </summary>
    public int? DateShiftDays { get; set; }

    /// <summary>
    /// The rules, starting with <see cref="Hl7Anonymizer.DefaultRules"/>. Add your own to cover more fields; when
    /// several rules name the same segment and field, the last one wins, so adding
    /// <c>new AnonymizeRule("PID", 7, AnonymizeAction.Keep)</c> keeps dates of birth.
    /// </summary>
    public List<AnonymizeRule> Rules { get; } = [.. Hl7Anonymizer.DefaultRules];

    /// <summary>Remove custom Z segments (their content is unknown, so it may be identifying). Default true.</summary>
    public bool RemoveZSegments { get; set; } = true;

    /// <summary>
    /// Redact OBX-5 when OBX-2 is a text type (TX, FT, ST, CF), and empty it for embedded data (ED, RP).
    /// Reports and notes often name the patient. Numeric and coded results are kept. Default true.
    /// </summary>
    public bool RedactTextObservations { get; set; } = true;
}

/// <summary>
/// Makes test data from real messages: replaces names, identifiers, addresses, phone numbers and free text
/// with fictional values and moves dates, while keeping the message structure, codes and results, so the
/// output still exercises interfaces realistically.
/// </summary>
/// <remarks>
/// <para>
/// This is a best-effort tool for building test data, not a certified de-identification method. It covers the
/// standard HL7 v2.5.1 locations of personal data in common segments (see <see cref="DefaultRules"/>). Data
/// that senders put in unexpected places (a name typed into a comment code, a local Z segment you choose to
/// keep, identifiers inside free text of fields not listed) is not found. Review samples of the output before
/// it leaves a controlled environment, and follow your organisation's information governance rules.
/// </para>
/// <para>Thread-safe: one instance can be used by parallel pipeline workers.</para>
/// </remarks>
public sealed class Hl7Anonymizer
{
    /// <summary>The text placed in redacted fields.</summary>
    public const string RedactedText = "[REDACTED]";

    private static readonly string[] Surnames =
    [
        "ASHFORD", "BRAMLEY", "CALDWELL", "DORSEY", "ELLISON", "FAIRBANK", "GARLAND", "HOLLOWAY", "IRVING", "JARVIS",
        "KENDALL", "LANGLEY", "MARLOWE", "NORTHCOTT", "OAKLEY", "PRESCOTT", "QUINCEY", "RADCLIFFE", "SHERWOOD", "THORNTON",
        "UPTON", "VARLEY", "WAINWRIGHT", "YARDLEY", "ABBOTT", "BECKETT", "CROSSLEY", "DRAYTON", "EASTWOOD", "FENWICK",
        "GOODWIN", "HARTLEY",
    ];

    private static readonly string[] GivenNames =
    [
        "ALEX", "BAILEY", "CAMERON", "DREW", "ELLIS", "FINLEY", "GRAY", "HARPER", "JORDAN", "KAI", "LOGAN", "MORGAN",
        "NOEL", "OAKLEY", "PARKER", "QUINN", "REESE", "RILEY", "ROWAN", "SAGE", "SKYLER", "TAYLOR", "VAL", "WREN",
        "ARDEN", "BLAKE", "CASEY", "DALE", "EDEN", "FRANKIE", "JESSIE", "SAM",
    ];

    private static readonly HashSet<string> TextTypes = ["TX", "FT", "ST", "CF"];
    private static readonly HashSet<string> EmbeddedTypes = ["ED", "RP"];

    private readonly byte[] _key;
    private readonly int _dateShift;
    private readonly Dictionary<string, Dictionary<int, AnonymizeAction>> _rules;
    private readonly bool _removeZ;
    private readonly bool _redactText;

    public Hl7Anonymizer(Hl7AnonymizerOptions? options = null)
    {
        options ??= new Hl7AnonymizerOptions();
        if (options.Key is { } key)
        {
            if (key.Length < 32) throw new ArgumentException("The key must be at least 32 bytes.", nameof(options));
            _key = (byte[])key.Clone();
        }
        else
        {
            _key = RandomNumberGenerator.GetBytes(32);
        }

        if (options.DateShiftDays is { } days)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(Math.Abs(days), 36_500, nameof(options.DateShiftDays));
            _dateShift = days;
        }
        else
        {
            int n = (int)(BitConverter.ToUInt32(Mac("date-shift")) % 730); // 0..729
            _dateShift = n < 365 ? n - 365 : n - 364;                         // -365..-1, 1..365
        }

        _rules = new(StringComparer.Ordinal);
        foreach (var rule in options.Rules)
        {
            ArgumentNullException.ThrowIfNull(rule);
            ArgumentOutOfRangeException.ThrowIfLessThan(rule.Field, 1);
            if (!_rules.TryGetValue(rule.Segment, out var fields)) _rules[rule.Segment] = fields = [];
            fields[rule.Field] = rule.Action;
        }
        _removeZ = options.RemoveZSegments;
        _redactText = options.RedactTextObservations;
    }

    /// <summary>Creates a random key suitable for <see cref="Hl7AnonymizerOptions.Key"/>.</summary>
    public static byte[] CreateKey() => RandomNumberGenerator.GetBytes(32);

    /// <summary>The number of days dates are moved by.</summary>
    public int DateShiftDays => _dateShift;

    /// <summary>Personal-data fields in common HL7 v2.5.1 segments.</summary>
    public static IReadOnlyList<AnonymizeRule> DefaultRules { get; } = BuildDefaultRules();

    private static List<AnonymizeRule> BuildDefaultRules()
    {
        var list = new List<AnonymizeRule>();
        void Add(string segment, AnonymizeAction action, params int[] fields) =>
            list.AddRange(fields.Select(f => new AnonymizeRule(segment, f, action)));

        Add("MSH", AnonymizeAction.Date, 7);
        Add("EVN", AnonymizeAction.Date, 2, 3, 6);
        Add("EVN", AnonymizeAction.Staff, 5);

        // Patient
        Add("PID", AnonymizeAction.Identifier, 2, 3, 4, 18, 19, 21);
        Add("PID", AnonymizeAction.Name, 5, 6, 9);
        Add("PID", AnonymizeAction.Date, 7, 29);
        Add("PID", AnonymizeAction.Address, 11);
        Add("PID", AnonymizeAction.Phone, 13, 14);
        Add("PID", AnonymizeAction.Remove, 12, 20, 23);
        Add("PD1", AnonymizeAction.Staff, 4);

        // Next of kin, guarantor, insurance, merge
        Add("NK1", AnonymizeAction.Name, 2, 30);
        Add("NK1", AnonymizeAction.Address, 4, 32);
        Add("NK1", AnonymizeAction.Phone, 5, 6, 31);
        Add("NK1", AnonymizeAction.Date, 8, 9, 16);
        Add("NK1", AnonymizeAction.Identifier, 33, 37);
        Add("GT1", AnonymizeAction.Identifier, 2, 12);
        Add("GT1", AnonymizeAction.Name, 3, 4);
        Add("GT1", AnonymizeAction.Address, 5);
        Add("GT1", AnonymizeAction.Phone, 6, 7);
        Add("GT1", AnonymizeAction.Date, 8);
        Add("IN1", AnonymizeAction.Name, 16);
        Add("IN1", AnonymizeAction.Date, 18);
        Add("IN1", AnonymizeAction.Address, 19);
        Add("IN1", AnonymizeAction.Identifier, 36, 49);
        Add("MRG", AnonymizeAction.Identifier, 1, 2, 3, 4, 5, 6);
        Add("MRG", AnonymizeAction.Name, 7);

        // Visit
        Add("PV1", AnonymizeAction.Staff, 7, 8, 9, 17, 52);
        Add("PV1", AnonymizeAction.Identifier, 19, 50);
        Add("PV1", AnonymizeAction.Date, 44, 45);

        // Orders and results
        Add("ORC", AnonymizeAction.Identifier, 2, 3);
        Add("ORC", AnonymizeAction.Date, 9);
        Add("ORC", AnonymizeAction.Staff, 10, 11, 12);
        Add("OBR", AnonymizeAction.Identifier, 2, 3);
        Add("OBR", AnonymizeAction.Date, 6, 7, 8, 14, 22);
        Add("OBR", AnonymizeAction.Staff, 16, 28);
        Add("OBR", AnonymizeAction.Remove, 32, 33, 34, 35);
        Add("OBX", AnonymizeAction.Date, 14, 19);
        Add("OBX", AnonymizeAction.Staff, 16);
        Add("NTE", AnonymizeAction.Redact, 3);
        Add("DG1", AnonymizeAction.Date, 5);
        Add("DG1", AnonymizeAction.Staff, 16);
        Add("AL1", AnonymizeAction.Date, 6);
        return list;
    }

    /// <summary>Anonymises a message in place.</summary>
    public void Anonymize(Hl7Message message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (_removeZ)
        {
            foreach (var z in message.Segments.Where(s => s.Name.StartsWith('Z')).ToList())
                message.RemoveSegment(z);
        }

        foreach (var segment in message.Segments)
        {
            if (_rules.TryGetValue(segment.Name, out var fields))
            {
                foreach (var (field, action) in fields)
                {
                    if (segment.FieldOrNull(field) is { IsEmpty: false, IsDelimiterField: false })
                        Apply(segment, field, action);
                }
            }

            if (_redactText && segment.Name == "OBX")
            {
                string type = segment.GetValue(2).Trim().ToUpperInvariant();
                if (TextTypes.Contains(type) && segment.FieldOrNull(5) is { IsEmpty: false })
                    segment.SetValue(5, RedactedText);
                else if (EmbeddedTypes.Contains(type))
                    segment.SetValue(5, null);
            }
        }
    }

    /// <summary>Anonymises a message given as text and returns the result.</summary>
    public string Anonymize(string messageText)
    {
        var message = Hl7Message.Parse(messageText);
        Anonymize(message);
        return message.ToString();
    }

    private void Apply(Hl7Segment s, int f, AnonymizeAction action)
    {
        switch (action)
        {
            case AnonymizeAction.Keep:
                return;
            case AnonymizeAction.Remove:
                s.SetValue(f, null);
                return;
            case AnonymizeAction.Redact:
                s.SetValue(f, RedactedText);
                return;
        }

        int reps = s.Field(f).Repetitions.Count;
        for (int r = 1; r <= reps; r++)
        {
            switch (action)
            {
                case AnonymizeAction.Identifier:
                    Replace(s, f, r, 1, v => Pseudonym("id", v));
                    break;
                case AnonymizeAction.Name:
                    Replace(s, f, r, 1, v => Pick(Surnames, "surname", v));
                    Replace(s, f, r, 2, v => Pick(GivenNames, "given", v));
                    Clear(s, f, r, 3, 4, 6, 8, 9, 10, 11, 12, 13, 14);
                    break;
                case AnonymizeAction.Staff:
                    Replace(s, f, r, 1, v => Pseudonym("id", v));
                    Replace(s, f, r, 2, v => Pick(Surnames, "surname", v));
                    Replace(s, f, r, 3, v => Pick(GivenNames, "given", v));
                    Clear(s, f, r, 4, 5);
                    break;
                case AnonymizeAction.Date:
                    Replace(s, f, r, 1, ShiftDate);
                    break;
                case AnonymizeAction.Address:
                    Replace(s, f, r, 1, v => $"{1 + Number("street", v, 99)} {Pick(Surnames, "street", v)} STREET");
                    Clear(s, f, r, 2, 8, 9, 10, 11, 12, 13, 14);
                    Replace(s, f, r, 5, PostcodeDistrict);
                    break;
                case AnonymizeAction.Phone:
                    var rep = s.Field(f).Repetition(r);
                    for (int c = 1; c <= rep.Components.Count; c++)
                    {
                        if (c is 2 or 3) continue; // use code and equipment type, e.g. PRN^PH
                        Replace(s, f, r, c, c == 4 ? v => $"user{Hex("email", v, 8)}@example.invalid" : v => Pseudonym("phone", v, lettersToo: false));
                    }
                    break;
            }
        }
    }

    private static void Replace(Hl7Segment s, int f, int r, int c, Func<string, string> map)
    {
        // Raw text keeps sub-components (e.g. a surname with prefix) together as one value to map.
        string raw = s.GetRawValue(f, c, null, r);
        if (raw.Length == 0) return;
        s.SetValue(f, map(s.Encoding.Unescape(raw)), c, null, r);
    }

    private static void Clear(Hl7Segment s, int f, int r, params int[] components)
    {
        foreach (int c in components)
        {
            if (s.GetRawValue(f, c, null, r).Length > 0) s.SetValue(f, null, c, null, r);
        }
    }

    private byte[] Mac(string purpose, string value = "")
    {
        byte[] input = Encoding.UTF8.GetBytes(purpose + "\u001f" + value);
        return HMACSHA256.HashData(_key, input);
    }

    private string Pick(string[] list, string purpose, string value) =>
        list[Number(purpose, value.Trim().ToUpperInvariant(), list.Length)];

    private int Number(string purpose, string value, int max) =>
        (int)(BitConverter.ToUInt32(Mac(purpose, value)) % (uint)max);

    private string Hex(string purpose, string value, int length) =>
        Convert.ToHexStringLower(Mac(purpose, value.Trim().ToLowerInvariant()))[..length];

    /// <summary>Same length and shape: each digit becomes a digit, each letter a letter of the same case; other characters stay.</summary>
    private string Pseudonym(string purpose, string value, bool lettersToo = true)
    {
        var sb = new StringBuilder(value.Length);
        byte[] block = [];
        for (int i = 0; i < value.Length; i++)
        {
            if (i % 32 == 0) block = Mac(purpose, $"{i / 32}\u001f{value}");
            byte b = block[i % 32];
            char ch = value[i];
            sb.Append(ch switch
            {
                >= '0' and <= '9' => (char)('0' + b % 10),
                >= 'A' and <= 'Z' when lettersToo => (char)('A' + b % 26),
                >= 'a' and <= 'z' when lettersToo => (char)('a' + b % 26),
                _ => ch,
            });
        }
        return sb.ToString();
    }

    /// <summary>Moves yyyy[MM[dd[time]]] by the date shift, keeping precision; anything unreadable is removed.</summary>
    private string ShiftDate(string value)
    {
        string v = value.Trim();
        int digits = 0;
        while (digits < v.Length && digits < 8 && char.IsAsciiDigit(v[digits])) digits++;
        if (digits is not (4 or 6 or 8)) return string.Empty;

        string padded = v[..digits] + "0101"[(digits - 4)..];
        if (!DateOnly.TryParseExact(padded, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return string.Empty;
        DateOnly shifted;
        try
        {
            shifted = date.AddDays(_dateShift);
        }
        catch (ArgumentOutOfRangeException)
        {
            return string.Empty;
        }
        return shifted.ToString("yyyyMMdd", CultureInfo.InvariantCulture)[..digits] + v[digits..];
    }

    /// <summary>UK <c>LS1 1AA</c> → <c>LS1</c>; US <c>90210-1234</c> → <c>902</c>; otherwise the first three characters.</summary>
    private static string PostcodeDistrict(string value)
    {
        string v = value.Trim();
        int space = v.IndexOf(' ', StringComparison.Ordinal);
        if (space > 0) return v[..space];
        return v.Length > 3 ? v[..3] : v;
    }
}
