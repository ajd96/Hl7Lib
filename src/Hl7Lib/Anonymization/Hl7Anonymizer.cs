using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Hl7Lib.Validation;

namespace Hl7Lib.Anonymization;

/// <summary>What the anonymiser does to one field. Parts of a field an action does not mention are removed.</summary>
public enum AnonymizeAction
{
    /// <summary>
    /// Leave the whole field exactly as it is, including any free text in it. Only for fields you know cannot identify
    /// anyone; for coded fields prefer <see cref="Code"/>.
    /// </summary>
    Keep,

    /// <summary>Empty the field. This is what happens to every field without a rule.</summary>
    Remove,

    /// <summary>Replace the whole field with <c>[REDACTED]</c> when it has a value (free text).</summary>
    Redact,

    /// <summary>
    /// A coded or structural value (CWE, CE, IS, ID, PL, SI...): components 1, 3, 4, 6, 7 and 8 are kept when they look
    /// like codes (short, no spaces). Descriptions and original text (components 2, 5, 9...) are removed, because senders
    /// type free text there.
    /// </summary>
    Code,

    /// <summary>
    /// An identifier (CX, EI, ST): the first component is replaced with a pseudonym of the same shape
    /// (digits stay digits, letters stay letters). Assigning authority and type code are kept.
    /// </summary>
    Identifier,

    /// <summary>A person's name (XPN): surname and given name become fictional names; title (MR, MRS, DR...) and name type are kept.</summary>
    Name,

    /// <summary>A staff member (XCN): ID, surname and given name are pseudonymised; title, assigning authority and ID type are kept.</summary>
    Staff,

    /// <summary>
    /// A date or date/time (DT, DTM, TS): moved by the patient's number of days, keeping its precision and time of day.
    /// Anything that is not a valid HL7 date is removed.
    /// </summary>
    Date,

    /// <summary>
    /// An address (XAD): street and town become fictional, UK and US postcodes are cut to their area (others are removed);
    /// state and country codes and address type are kept.
    /// </summary>
    Address,

    /// <summary>A phone number or email (XTN): digits are pseudonymised, emails become <c>user…@example.invalid</c>, comments are removed.</summary>
    Phone,

    /// <summary>
    /// OBX-5: treated according to the value type in OBX-2. Numbers and codes are kept; names, identifiers, dates, addresses
    /// and phone numbers are handled as above; text and unknown types are redacted; embedded documents are removed.
    /// </summary>
    ObservationValue,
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
    /// Keep it secret: anyone holding it can turn pseudonyms back into the real identifiers.
    /// Default null: a random key for each <see cref="Hl7Anonymizer"/>, so pseudonyms are consistent within one
    /// instance and cannot be reproduced afterwards.
    /// </summary>
    public byte[]? Key { get; set; }

    /// <summary>
    /// Days every date is moved by. Default null (recommended): a different offset for each patient, between −365 and +365
    /// days and never 0, derived from the key and the patient's first identifier. One patient's dates all move together, so
    /// ages and intervals are preserved, but knowing one patient's real date reveals nothing about the others. A fixed
    /// number moves everyone by the same amount: one known date then unlocks the whole data set.
    /// </summary>
    public int? DateShiftDays { get; set; }

    /// <summary>
    /// The rules, starting with <see cref="Hl7Anonymizer.DefaultRules"/>. They list what is kept: a field without a rule is
    /// emptied, and a segment without any rule is removed (including all Z segments). Add rules to keep more; when several
    /// name the same segment and field, the last one wins.
    /// </summary>
    public List<AnonymizeRule> Rules { get; } = [.. Hl7Anonymizer.DefaultRules];

    /// <summary>
    /// Redact OBX-5 when OBX-2 is a text type (TX, FT, ST, CF). Default true: reports and notes often name the patient. Set
    /// false only when you know these values are safe, e.g. ST used for results such as <c>Negative</c>.
    /// </summary>
    public bool RedactTextObservations { get; set; } = true;
}

/// <summary>
/// Makes test data from real messages: replaces names, identifiers, addresses and phone numbers with fictional values,
/// moves dates, and keeps only the fields known to be safe, so the output still exercises interfaces realistically.
/// </summary>
/// <remarks>
/// <para>
/// It works from an allow list: anything without a rule is removed, so data in unexpected places is dropped rather than
/// passed through. It is still a best-effort tool for building test data, not a certified de-identification method: a name
/// typed into a field that should hold a code looks like a code, and unusual combinations of results, ward and dates can
/// point to a person. Review samples of the output before it leaves a controlled environment, and follow your
/// organisation's information governance rules.
/// </para>
/// <para>Thread-safe: one instance can be used by parallel pipeline workers.</para>
/// </remarks>
public sealed partial class Hl7Anonymizer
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

    private static readonly string[] Towns = ["TESTFORD", "SAMPLETON", "MOCKBRIDGE", "EXAMPLEBY", "DEMOWICK", "TRIALHAM", "PLACEHOLM", "FIXTUREFIELD"];

    private static readonly HashSet<string> Titles = new(StringComparer.OrdinalIgnoreCase)
        { "MR", "MRS", "MS", "MISS", "MX", "DR", "PROF", "SIR", "DAME", "LADY", "LORD", "REV" };

    private readonly byte[] _key;
    private readonly int? _fixedShift;
    private readonly Dictionary<string, Dictionary<int, AnonymizeAction>> _rules = new(StringComparer.OrdinalIgnoreCase);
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
            ArgumentOutOfRangeException.ThrowIfGreaterThan(Math.Abs((long)days), 36_500, nameof(options.DateShiftDays));
        _fixedShift = options.DateShiftDays;

        foreach (var rule in options.Rules)
        {
            ArgumentNullException.ThrowIfNull(rule);
            ArgumentOutOfRangeException.ThrowIfLessThan(rule.Field, 1);
            if (!_rules.TryGetValue(rule.Segment, out var fields)) _rules[rule.Segment] = fields = [];
            fields[rule.Field] = rule.Action;
        }
        _redactText = options.RedactTextObservations;
    }

    /// <summary>Creates a random key suitable for <see cref="Hl7AnonymizerOptions.Key"/>.</summary>
    public static byte[] CreateKey() => RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// The fields kept, and how, in common HL7 v2.5.1 segments. Everything else is removed.
    /// </summary>
    public static IReadOnlyList<AnonymizeRule> DefaultRules { get; } = BuildDefaultRules();

    private static List<AnonymizeRule> BuildDefaultRules()
    {
        var list = new List<AnonymizeRule>();
        void Add(string segment, AnonymizeAction action, params int[] fields) =>
            list.AddRange(fields.Select(f => new AnonymizeRule(segment, f, action)));

        // Header. The control ID is pseudonymised because it often contains the real date and time.
        Add("MSH", AnonymizeAction.Keep, 3, 4, 5, 6, 9, 11, 12, 18, 21);
        Add("MSH", AnonymizeAction.Code, 15, 16, 17, 19);
        Add("MSH", AnonymizeAction.Date, 7);
        Add("MSH", AnonymizeAction.Identifier, 10);
        Add("MSA", AnonymizeAction.Code, 1);
        Add("MSA", AnonymizeAction.Identifier, 2);
        Add("EVN", AnonymizeAction.Code, 1, 4);
        Add("EVN", AnonymizeAction.Date, 2, 3, 6);
        Add("EVN", AnonymizeAction.Staff, 5);

        // Patient
        Add("PID", AnonymizeAction.Code, 1, 8, 30);
        Add("PID", AnonymizeAction.Identifier, 2, 3, 4, 18, 19, 21);
        Add("PID", AnonymizeAction.Name, 5, 6, 9);
        Add("PID", AnonymizeAction.Date, 7, 29, 33);
        Add("PID", AnonymizeAction.Address, 11);
        Add("PID", AnonymizeAction.Phone, 13, 14);
        Add("PD1", AnonymizeAction.Staff, 4);
        Add("MRG", AnonymizeAction.Identifier, 1, 2, 3, 4, 5, 6);
        Add("MRG", AnonymizeAction.Name, 7);

        // Next of kin, guarantor, insurance
        Add("NK1", AnonymizeAction.Code, 1, 3, 7);
        Add("NK1", AnonymizeAction.Name, 2, 30);
        Add("NK1", AnonymizeAction.Address, 4, 32);
        Add("NK1", AnonymizeAction.Phone, 5, 6, 31);
        Add("NK1", AnonymizeAction.Date, 8, 9, 16);
        Add("NK1", AnonymizeAction.Identifier, 33, 37);
        Add("GT1", AnonymizeAction.Code, 1, 9, 10, 11);
        Add("GT1", AnonymizeAction.Identifier, 2, 12);
        Add("GT1", AnonymizeAction.Name, 3, 4);
        Add("GT1", AnonymizeAction.Address, 5);
        Add("GT1", AnonymizeAction.Phone, 6, 7);
        Add("GT1", AnonymizeAction.Date, 8);
        Add("IN1", AnonymizeAction.Code, 1, 2, 3, 15, 17);
        Add("IN1", AnonymizeAction.Name, 16);
        Add("IN1", AnonymizeAction.Date, 12, 13, 18);
        Add("IN1", AnonymizeAction.Address, 19);
        Add("IN1", AnonymizeAction.Identifier, 36, 49);

        // Visit
        Add("PV1", AnonymizeAction.Code, 1, 2, 3, 4, 6, 10, 14, 18, 36);
        Add("PV1", AnonymizeAction.Staff, 7, 8, 9, 17, 52);
        Add("PV1", AnonymizeAction.Identifier, 5, 19, 50);
        Add("PV1", AnonymizeAction.Date, 44, 45);
        Add("PV2", AnonymizeAction.Code, 3);
        Add("PV2", AnonymizeAction.Date, 8, 9);
        Add("ROL", AnonymizeAction.Code, 2, 3);
        Add("ROL", AnonymizeAction.Identifier, 1);
        Add("ROL", AnonymizeAction.Staff, 4);
        Add("ROL", AnonymizeAction.Date, 5, 6);

        // Orders and results
        Add("ORC", AnonymizeAction.Code, 1, 5);
        Add("ORC", AnonymizeAction.Identifier, 2, 3, 4);
        Add("ORC", AnonymizeAction.Date, 9, 15);
        Add("ORC", AnonymizeAction.Staff, 10, 11, 12);
        Add("OBR", AnonymizeAction.Code, 1, 4, 5, 11, 24, 25);
        Add("OBR", AnonymizeAction.Identifier, 2, 3);
        Add("OBR", AnonymizeAction.Date, 6, 7, 8, 14, 22);
        Add("OBR", AnonymizeAction.Staff, 10, 16, 28);
        Add("OBR", AnonymizeAction.Phone, 17);
        Add("OBX", AnonymizeAction.Code, 1, 2, 3, 4, 6, 7, 8, 10, 11, 17);
        Add("OBX", AnonymizeAction.ObservationValue, 5);
        Add("OBX", AnonymizeAction.Date, 14, 19);
        Add("OBX", AnonymizeAction.Staff, 16);
        Add("SPM", AnonymizeAction.Code, 1, 4, 8);
        Add("SPM", AnonymizeAction.Identifier, 2);
        Add("SPM", AnonymizeAction.Date, 17, 18);
        Add("NTE", AnonymizeAction.Code, 1, 2, 4);
        Add("NTE", AnonymizeAction.Redact, 3);

        // Clinical
        Add("DG1", AnonymizeAction.Code, 1, 2, 3, 6, 15);
        Add("DG1", AnonymizeAction.Date, 5);
        Add("DG1", AnonymizeAction.Staff, 16);
        Add("AL1", AnonymizeAction.Code, 1, 2, 3, 4);
        Add("AL1", AnonymizeAction.Date, 6);
        Add("PR1", AnonymizeAction.Code, 1, 2, 3);
        Add("PR1", AnonymizeAction.Date, 5);
        Add("RXA", AnonymizeAction.Code, 1, 2, 5, 6, 7, 20, 21);
        Add("RXA", AnonymizeAction.Date, 3, 4);
        Add("RXA", AnonymizeAction.Staff, 10);
        Add("RXR", AnonymizeAction.Code, 1, 2);

        // Scheduling and documents
        Add("SCH", AnonymizeAction.Identifier, 1, 2);
        Add("SCH", AnonymizeAction.Code, 6, 7, 8, 9, 10, 25);
        Add("SCH", AnonymizeAction.Staff, 12, 16, 20);
        Add("RGS", AnonymizeAction.Code, 1, 2);
        Add("AIS", AnonymizeAction.Code, 1, 2, 3, 7, 8, 10);
        Add("AIS", AnonymizeAction.Date, 4);
        Add("AIL", AnonymizeAction.Code, 1, 2, 3, 4);
        Add("AIL", AnonymizeAction.Date, 6);
        Add("AIP", AnonymizeAction.Code, 1, 2, 4);
        Add("AIP", AnonymizeAction.Staff, 3);
        Add("AIP", AnonymizeAction.Date, 6);
        Add("TXA", AnonymizeAction.Code, 1, 2, 3, 17, 18, 19);
        Add("TXA", AnonymizeAction.Date, 4, 6, 7, 8);
        Add("TXA", AnonymizeAction.Staff, 5, 9, 10, 11);
        Add("TXA", AnonymizeAction.Identifier, 12, 13);
        return list;
    }

    /// <summary>Anonymises a message in place.</summary>
    public void Anonymize(Hl7Message message)
    {
        ArgumentNullException.ThrowIfNull(message);

        // Before anything is changed: the dates of the header and of each patient move by that patient's offset.
        string fallback = message.ToString();
        var shifts = message.Segments.Where(s => s.Name.Equals("PID", StringComparison.OrdinalIgnoreCase)).Select(s => ShiftFor(s, fallback)).ToList();
        int shift = shifts.Count > 0 ? shifts[0] : ShiftFor(null, fallback);

        message.RemoveSegmentsWhere(s => !_rules.ContainsKey(s.Name));

        int patient = 0;
        foreach (var segment in message.Segments)
        {
            if (segment.Name.Equals("PID", StringComparison.OrdinalIgnoreCase) && patient < shifts.Count) shift = shifts[patient++];
            AnonymizeSegment(segment, _rules.GetValueOrDefault(segment.Name) ?? [], shift);
        }
    }

    /// <summary>Anonymises a message given as text and returns the result.</summary>
    public string Anonymize(string messageText)
    {
        var message = Hl7Message.Parse(messageText);
        Anonymize(message);
        return message.ToString();
    }

    /// <summary>The number of days a patient's dates move by, given their first identifier (PID-3-1).</summary>
    public int GetDateShiftDays(string patientId)
    {
        ArgumentNullException.ThrowIfNull(patientId);
        if (_fixedShift is { } days) return days;
        int n = Number("date-shift", patientId.Trim().ToUpperInvariant(), 730); // 0..729
        return n < 365 ? n - 365 : n - 364;                                  // -365..-1, 1..365
    }

    private int ShiftFor(Hl7Segment? pid, string wholeMessage)
    {
        foreach (int field in (int[])[3, 2, 18, 19])
        {
            if (pid?.GetValue(field, 1) is { } id && !string.IsNullOrWhiteSpace(id)) return GetDateShiftDays(id);
        }
        return GetDateShiftDays("message\u001f" + wholeMessage); // nobody to stay consistent with: an offset for this message alone
    }

    private void AnonymizeSegment(Hl7Segment segment, Dictionary<int, AnonymizeAction> rules, int shift)
    {
        // OBX-5 depends on OBX-2, so look at it before the loop changes anything.
        string valueType = segment.GetValue(2, 1).Trim().ToUpperInvariant();
        for (int f = 1; f <= segment.FieldCount; f++)
        {
            if (segment.Fields[f - 1] is { IsDelimiterField: true } or { Raw.Length: 0 }) continue;
            var action = rules.GetValueOrDefault(f, AnonymizeAction.Remove);
            if (action == AnonymizeAction.ObservationValue) action = ActionForValueType(valueType);
            Apply(segment, f, action, shift);
        }
        segment.TrimTrailingEmptyFields();
    }

    private AnonymizeAction ActionForValueType(string type) => type switch
    {
        "NM" or "SN" or "TM" or "CE" or "CWE" or "CNE" or "ID" or "IS" or "SI" => AnonymizeAction.ObservationValue,
        "DT" or "DTM" or "TS" => AnonymizeAction.Date,
        "CX" or "CK" or "EI" => AnonymizeAction.Identifier,
        "XPN" or "PN" => AnonymizeAction.Name,
        "XCN" or "CN" => AnonymizeAction.Staff,
        "XAD" or "AD" => AnonymizeAction.Address,
        "XTN" or "TN" => AnonymizeAction.Phone,
        "ED" or "RP" => AnonymizeAction.Remove,
        "TX" or "FT" or "ST" or "CF" when !_redactText => AnonymizeAction.Keep,
        _ => AnonymizeAction.Redact,
    };

    private void Apply(Hl7Segment s, int f, AnonymizeAction action, int shift)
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

        // Rebuild each repetition from the parts the action knows how to handle; whatever else was there is gone.
        var e = s.Encoding;
        bool number = action == AnonymizeAction.ObservationValue && s.GetValue(2, 1).Trim().ToUpperInvariant() is "NM" or "SN" or "TM";
        var repetitions = s.GetRawValue(f).Split(e.RepetitionSeparator).Select(raw =>
        {
            string[] input = raw.Split(e.ComponentSeparator);
            var output = new string[input.Length];
            for (int c = 1; c <= input.Length; c++)
            {
                string value = e.Unescape(input[c - 1]);
                string? result = value.Trim().Length == 0 ? null
                    : number ? KeepNumber(value)
                    : MapComponent(action, c, value, input[c - 1], shift, e);
                output[c - 1] = result ?? string.Empty;
            }
            return string.Join(e.ComponentSeparator, output).TrimEnd(e.ComponentSeparator);
        });
        s.SetRawValue(f, string.Join(e.RepetitionSeparator, repetitions));
    }

    /// <summary>The encoded replacement for one component, or null to remove it.</summary>
    private string? MapComponent(AnonymizeAction action, int c, string value, string raw, int shift, Hl7Encoding e)
    {
        string? KeepCode(int maxLength = 40) => IsCode(raw, maxLength, e) ? raw : null;

        return (action, c) switch
        {
            (AnonymizeAction.Code or AnonymizeAction.ObservationValue, 1 or 3 or 4 or 6 or 7 or 8) => KeepCode(),

            (AnonymizeAction.Identifier, 1) => e.Escape(ShapePermutation.Map(_key, "id", value)),
            (AnonymizeAction.Identifier, 4 or 5) => KeepCode(),

            (AnonymizeAction.Name, 1) => Pick(Surnames, "surname", value),
            (AnonymizeAction.Name, 2) => Pick(GivenNames, "given", value),
            (AnonymizeAction.Name, 5) => Titles.Contains(value.Trim().TrimEnd('.')) ? raw : null,
            (AnonymizeAction.Name, 7) => KeepCode(3),

            (AnonymizeAction.Staff, 1) => e.Escape(ShapePermutation.Map(_key, "id", value)),
            (AnonymizeAction.Staff, 2) => Pick(Surnames, "surname", value),
            (AnonymizeAction.Staff, 3) => Pick(GivenNames, "given", value),
            (AnonymizeAction.Staff, 6) => Titles.Contains(value.Trim().TrimEnd('.')) ? raw : null,
            (AnonymizeAction.Staff, 9 or 13) => KeepCode(),
            (AnonymizeAction.Staff, 10) => KeepCode(3),

            (AnonymizeAction.Date, 1) => ShiftDate(value, shift),

            (AnonymizeAction.Address, 1) => $"{1 + Number("street", value, 99)} {Pick(Surnames, "street", value)} STREET",
            (AnonymizeAction.Address, 3) => Pick(Towns, "town", value),
            (AnonymizeAction.Address, 4 or 6 or 7) => KeepCode(3),
            (AnonymizeAction.Address, 5) => PostcodeArea(value),

            (AnonymizeAction.Phone, 1 or 4 or 12) => value.Contains('@', StringComparison.Ordinal)
                ? $"user{Hex("email", value, 12)}@example.invalid"
                : c == 4 ? null : Phone(value, e),
            (AnonymizeAction.Phone, 2 or 3) => KeepCode(10),
            (AnonymizeAction.Phone, 5 or 6 or 7 or 8) => Phone(value, e),
            _ => null,
        };
    }

    [GeneratedRegex(@"^[A-Za-z0-9._:+/*%\[\]{}<>=#()-]+\z")]
    private static partial Regex CodeRegex();

    /// <summary>
    /// Short and without spaces, in every sub-component. A run of 9 or 10 digits could be a national patient number, but it
    /// is also a normal SNOMED CT code, so length alone cannot decide; fields that hold patient numbers have their own rules.
    /// </summary>
    private static bool IsCode(string raw, int maxLength, Hl7Encoding e) =>
        raw.Length <= maxLength * 3 && raw.Split(e.SubComponentSeparator)
            .Select(sub => e.Unescape(sub)).All(sub => sub.Length <= maxLength && (sub.Length == 0 || CodeRegex().IsMatch(sub)));

    [GeneratedRegex(@"^(<|>|<=|>=|=|<>|-|/|:|\+|[+-]?[0-9]{0,7}(\.[0-9]{1,8})?|[0-9]{4,6}\.[0-9]{1,4})\z")]
    private static partial Regex NumberRegex();

    /// <summary>A measurement. Eight or more digits before the decimal point is more likely an ID, phone number or date.</summary>
    private static string? KeepNumber(string value) => NumberRegex().IsMatch(value.Trim()) ? value.Trim() : null;

    /// <summary>Only the characters of a phone number are kept, with new digits; words are removed.</summary>
    private string? Phone(string value, Hl7Encoding e)
    {
        string phone = string.Concat(value.Where(ch => char.IsAsciiDigit(ch) || ch is '+' or '(' or ')' or '-' or ' ' or '.')).Trim();
        return phone.Any(char.IsAsciiDigit) ? e.Escape(ShapePermutation.Map(_key, "phone", phone)) : null;
    }

    private string Pick(string[] list, string purpose, string value) =>
        list[Number(purpose, value.Trim().ToUpperInvariant(), list.Length)];

    private int Number(string purpose, string value, int max) =>
        (int)(BitConverter.ToUInt32(ShapePermutation.Mac(_key, purpose, string.Empty, value)) % (uint)max);

    private string Hex(string purpose, string value, int length) =>
        Convert.ToHexStringLower(ShapePermutation.Mac(_key, purpose, string.Empty, value.Trim().ToLowerInvariant()))[..length];

    /// <summary>Moves yyyy[MM[dd[time]]], keeping precision; anything that is not a valid HL7 date is removed.</summary>
    private static string? ShiftDate(string value, int days)
    {
        string v = value.Trim();
        if (!Hl7DateTime.IsValid(v)) return null;
        int digits = v.AsSpan().IndexOfAnyExceptInRange('0', '9');
        digits = Math.Min(digits < 0 ? v.Length : digits, 8);

        string padded = v[..digits] + "0101"[(digits - 4)..];
        var date = DateOnly.ParseExact(padded, "yyyyMMdd", CultureInfo.InvariantCulture);
        long day = (long)date.DayNumber + days;
        if (day < DateOnly.MinValue.DayNumber || day > DateOnly.MaxValue.DayNumber) return null;
        return DateOnly.FromDayNumber((int)day).ToString("yyyyMMdd", CultureInfo.InvariantCulture)[..digits] + v[digits..];
    }

    [GeneratedRegex(@"^([A-Z]{1,2}[0-9][A-Z0-9]?) ?[0-9][A-Z]{2}\z")]
    private static partial Regex UkPostcode();

    [GeneratedRegex(@"^([0-9]{3})[0-9]{2}(-?[0-9]{4})?\z")]
    private static partial Regex UsZip();

    /// <summary>UK <c>LS1 1AA</c> → <c>LS1</c>; US <c>90210-1234</c> → <c>902</c>; anything else is removed.</summary>
    private static string? PostcodeArea(string value)
    {
        string v = value.Trim().ToUpperInvariant();
        var m = UkPostcode().Match(v);
        if (!m.Success) m = UsZip().Match(v);
        return m.Success ? m.Groups[1].Value : null;
    }
}
