using System.Buffers;
using System.Collections.Concurrent;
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
    /// type free text there. A value with 8 or more digits in a row is removed too, as it is more likely a date, patient
    /// number or phone number; OIDs, and SNOMED CT, dm+d and NDC codes with their coding system in the field, are kept.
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

    /// <summary>
    /// When the message was sent or recorded: moved like <see cref="Date"/>, but by a separate offset per patient. People
    /// often know when a message was sent, and with a shared offset that would reveal all the patient's other dates.
    /// </summary>
    SentDate,

    /// <summary>
    /// A date of birth: moved like <see cref="Date"/> and then up to a year earlier, by an amount of its own per patient,
    /// so that someone who knows the date of one event still cannot work out the date of birth. Ages come out up to a
    /// year too high. Use <see cref="Date"/> instead where exact ages matter more.
    /// </summary>
    BirthDate,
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
    /// days and never 0, derived from the key and the patient's identifiers. One patient's clinical dates all move
    /// together, so the intervals between them are preserved, but knowing one patient's real date reveals nothing about the
    /// others. Message times and dates of birth have offsets of their own (see <see cref="AnonymizeAction.SentDate"/> and
    /// <see cref="AnonymizeAction.BirthDate"/>). A fixed number moves every date of everyone by the same amount: one known
    /// date then unlocks the whole data set.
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

    /// <summary>Hashes that are ready for the next message: making one takes as long as a good part of a message.</summary>
    private readonly ConcurrentQueue<KeyedHash> _idleHashes = [];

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
        Add("MSH", AnonymizeAction.SentDate, 7);
        Add("MSH", AnonymizeAction.Identifier, 10);
        Add("MSA", AnonymizeAction.Code, 1);
        Add("MSA", AnonymizeAction.Identifier, 2);
        Add("EVN", AnonymizeAction.Code, 1, 4);
        Add("EVN", AnonymizeAction.SentDate, 2);
        Add("EVN", AnonymizeAction.Date, 3, 6);
        Add("EVN", AnonymizeAction.Staff, 5);

        // Patient
        Add("PID", AnonymizeAction.Code, 1, 8, 30);
        Add("PID", AnonymizeAction.Identifier, 2, 3, 4, 18, 19, 21);
        Add("PID", AnonymizeAction.Name, 5, 6, 9);
        Add("PID", AnonymizeAction.BirthDate, 7);
        Add("PID", AnonymizeAction.Date, 29);
        Add("PID", AnonymizeAction.SentDate, 33);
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
        Add("NK1", AnonymizeAction.Date, 8, 9);
        Add("NK1", AnonymizeAction.BirthDate, 16);
        Add("NK1", AnonymizeAction.Identifier, 33, 37);
        Add("GT1", AnonymizeAction.Code, 1, 9, 10, 11);
        Add("GT1", AnonymizeAction.Identifier, 2, 12);
        Add("GT1", AnonymizeAction.Name, 3, 4);
        Add("GT1", AnonymizeAction.Address, 5);
        Add("GT1", AnonymizeAction.Phone, 6, 7);
        Add("GT1", AnonymizeAction.BirthDate, 8);
        Add("IN1", AnonymizeAction.Code, 1, 2, 3, 15, 17);
        Add("IN1", AnonymizeAction.Name, 16);
        Add("IN1", AnonymizeAction.Date, 12, 13);
        Add("IN1", AnonymizeAction.BirthDate, 18);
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

    /// <summary>
    /// The most different identifiers and phone numbers replaced in one message: 20,000, which takes about a second. Real
    /// messages have far fewer; the limit stops a small hostile message from keeping a worker busy for minutes.
    /// </summary>
    public const int MaxPseudonyms = 20_000;

    /// <summary>Anonymises a message in place.</summary>
    /// <exception cref="Hl7Exception">
    /// The message has more than <see cref="MaxPseudonyms"/> identifiers, or a damaged header. It is then not, or only partly, anonymised: do not use it.
    /// </exception>
    public void Anonymize(Hl7Message message) => Anonymize(message, CancellationToken.None);

    /// <summary>Anonymises a message in place. If cancelled, the message is only partly anonymised: do not use it.</summary>
    /// <inheritdoc cref="Anonymize(Hl7Message)" path="/exception"/>
    public void Anonymize(Hl7Message message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!_idleHashes.TryDequeue(out var hash)) hash = new KeyedHash(_key);
        try
        {
            Anonymize(message, hash, cancellationToken);
        }
        catch
        {
            hash.Dispose(); // it may have been stopped halfway
            throw;
        }
        if (_idleHashes.Count < Environment.ProcessorCount) _idleHashes.Enqueue(hash);
        else hash.Dispose();
    }

    private void Anonymize(Hl7Message message, KeyedHash hash, CancellationToken cancellationToken)
    {
        // When the line break after the header is lost, the patient's fields become header fields, some of which are kept.
        if (DamagedHeaderField(message.Header) is { } damaged)
            throw new Hl7Exception($"MSH-{damaged} does not hold what it should, so the header may be damaged and hold patient data. The message was not anonymised.");
        for (int i = 1; i < message.Segments.Count; i++)
        {
            if (_rules.ContainsKey(message.Segments[i].Name) && HoldsAnotherSegment(message.Segments[i]))
                throw new Hl7Exception($"The line break after segment {i + 1} ({message.Segments[i].Name}) seems to be missing, so patient data may be in the wrong fields. The message was not anonymised.");
        }
        var pseudonyms = new Pseudonyms(hash, cancellationToken);

        // Before anything is changed: the dates of the header and of each patient move by that patient's offsets.
        // The offsets for "nobody" take the whole text, so they are worked out once, however many PID segments need them.
        var fallback = new Lazy<Shifts>(() => ShiftsFor("message\u001f" + message, hash));
        var shifts = message.Segments.Where(s => s.Name.Equals("PID", StringComparison.OrdinalIgnoreCase)).Select(s => ShiftFor(s, fallback, hash)).ToList();
        var shift = shifts.Count > 0 ? shifts[0] : ShiftFor(null, fallback, hash);

        message.RemoveSegmentsWhere(s => !_rules.ContainsKey(s.Name));

        int patient = 0;
        foreach (var segment in message.Segments)
        {
            if (segment.Name.Equals("PID", StringComparison.OrdinalIgnoreCase) && patient < shifts.Count) shift = shifts[patient++];
            AnonymizeSegment(segment, _rules.GetValueOrDefault(segment.Name) ?? [], shift, pseudonyms);
        }
    }

    /// <summary>
    /// The first header field that cannot be right, or null. Either its value has the wrong form, or it ends in the name of the
    /// segment that should have started on the next line (<c>8859/1PID</c>).
    /// </summary>
    private static int? DamagedHeaderField(Hl7Segment msh)
    {
        for (int f = 9; f <= 20; f++)
        {
            string value = msh.GetValue(f).Trim();
            if (value.Length == 0)
            {
                // Every header has a type. Without one it may have ended before it, with the patient's fields in the ones it keeps.
                if (f == 9) return f;
                continue;
            }
            bool right = f switch
            {
                9 => MessageTypeRegex().IsMatch(string.Join('^', value.Split(msh.Encoding.ComponentSeparator))),
                11 => ProcessingRegex().IsMatch(string.Join('^', value.Split(msh.Encoding.ComponentSeparator))),
                12 => VersionRegex().IsMatch(msh.GetValue(12, 1).Trim()),
                15 or 16 => value.Length <= 2,
                17 => value.Length <= 3,
                _ => true,
            };
            // A control ID may end in any letters. Three letters on their own can be a country, such as ZAF or SPM.
            if (!right || (f != 10 && SegmentNameAtEndRegex().IsMatch(value) && !(f == 17 && value.ToUpperInvariant() is "ZAF" or "ZMB" or "ZWE" or "SPM"))) return f;
        }
        return null;
    }

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9]{2})?(\^[A-Za-z0-9]{0,3})?(\^[A-Za-z0-9_]{0,7})?\z")]
    private static partial Regex MessageTypeRegex();

    [GeneratedRegex(@"^[A-Za-z]?(\^[A-Za-z]?)?\z")]
    private static partial Regex ProcessingRegex();

    [GeneratedRegex(@"^([0-9](\.[0-9]{1,2}){0,3})?\z")]
    private static partial Regex VersionRegex();

    /// <summary>
    /// True when a field ends in the name of another segment and the field after it looks like that segment's first: a line
    /// break was lost between the two.
    /// </summary>
    private static bool HoldsAnotherSegment(Hl7Segment segment)
    {
        for (int f = 1; f < segment.FieldCount; f++)
        {
            string raw = segment.Fields[f - 1].Raw;
            if (!EndsInSegmentName(raw) || !SetIdRegex().IsMatch(segment.Fields[f].Raw)) continue;
            // Also the abbreviation of a diagnosis.
            if (raw == "PID" && segment.Name.Equals("DG1", StringComparison.OrdinalIgnoreCase) && f == 3) continue;
            return true;
        }
        return false;
    }

    private static bool EndsInSegmentName(ReadOnlySpan<char> raw)
    {
        if (raw.Length < 3) return false;
        var before = raw[..^3];
        return raw[^3..] switch
        {
            // Not the words rapid, lipid, cupid, vapid, torpid and insipid.
            "PID" => !(before.EndsWith("RA") || before.EndsWith("LI") || before.EndsWith("CU") || before.EndsWith("VA") || before.EndsWith("TOR") || before.EndsWith("INSI")),
            "AL1" or "DG1" or "GT1" or "IN1" or "IN2" or "IN3" or "MRG" or "NK1" or "OBR" or "OBX" or "PD1" or "PR1" or "PV1" or "PV2" => true,
            "ACC" or "ORC" or "ROL" or "RXA" or "SCH" or "SPM" or "TXA" => before.IsEmpty || !char.IsAsciiLetter(before[^1]),
            _ => false,
        };
    }

    /// <summary>A sequence number or an order control code, or nothing.</summary>
    [GeneratedRegex(@"^([0-9]{0,4}|[A-Z]{2})\z")]
    private static partial Regex SetIdRegex();

    [GeneratedRegex(@"(ACC|AIG|AIL|AIP|AIS|AL1|ARV|DB1|DG1|ERR|EVN|FT1|GT1|IN[123]|MFI|MRG|MSA|NK1|NTE|OBR|OBX|ORC|PD1|PID|PR1|PV[12]|QAK|QPD|QRD|RCP|RGS|ROL|RX[A-Z]|SCH|SFT|SPM|TXA|UAC|Z[A-Z0-9]{2})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SegmentNameAtEndRegex();

    /// <summary>Anonymises a message given as text and returns the result.</summary>
    public string Anonymize(string messageText)
    {
        var message = Hl7Message.Parse(messageText);
        Anonymize(message);
        return message.ToString();
    }

    /// <summary>
    /// The number of days a patient's clinical dates (admission, observation...) move by. The identifier is a PID-3-1 value;
    /// for a patient with several, the one that sorts first, so the order they are sent in makes no difference.
    /// </summary>
    public int GetDateShiftDays(string patientId)
    {
        ArgumentNullException.ThrowIfNull(patientId);
        if (_fixedShift is { } days) return days;
        using var hash = new KeyedHash(_key);
        return Offset("date-shift", patientId, hash);
    }

    /// <summary>−365..−1 or 1..365.</summary>
    private static int Offset(string purpose, string id, KeyedHash hash)
    {
        int n = Number(purpose, id.Trim().ToUpperInvariant(), 730, hash); // 0..729
        return n < 365 ? n - 365 : n - 364;
    }

    /// <summary>The days one patient's dates move by, and whose they are. Knowing one must not reveal the other.</summary>
    private readonly record struct Shifts(int Clinical, int Sent, string Patient);

    private Shifts ShiftsFor(string id, KeyedHash hash)
    {
        if (_fixedShift is { } days) return new(days, days, string.Empty);
        return new(Offset("date-shift", id, hash), Offset("sent-shift", id, hash), id.Trim().ToUpperInvariant());
    }

    /// <summary>
    /// The days a date of birth moves by. It depends on the date too: a message can hold the birth dates of relatives, and a
    /// relative who knows their own must not be able to work out the patient's.
    /// </summary>
    private int BirthShift(string value, Shifts shifts, KeyedHash hash)
    {
        if (_fixedShift is { } days) return days;
        string date = value.Trim();
        // Earlier, never later, so nobody is born after their own admission.
        return shifts.Clinical - 1 - Number("birth-shift", $"{shifts.Patient}\u001f{date[..Math.Min(8, date.Length)]}", 365, hash);
    }

    private Shifts ShiftFor(Hl7Segment? pid, Lazy<Shifts> fallback, KeyedHash hash)
    {
        foreach (int field in (int[])[3, 2, 18, 19])
        {
            // Systems list a patient's identifiers in different orders, so pick one by its value rather than its position.
            string? id = pid?.GetRawValue(field).Split(pid.Encoding.RepetitionSeparator)
                .Select(rep => pid.Plain(Hl7Field.SlicePart(rep, pid.Encoding, 1, 1, null).ToString()).Trim().ToUpperInvariant())
                .Where(v => v.Length > 0 && v != "\"\"")
                .Min(StringComparer.Ordinal);
            if (id is not null) return ShiftsFor(id, hash);
        }
        return fallback.Value; // nobody to stay consistent with: offsets for this message alone
    }

    private void AnonymizeSegment(Hl7Segment segment, Dictionary<int, AnonymizeAction> rules, Shifts shift, Pseudonyms pseudonyms)
    {
        // OBX-5 depends on OBX-2, so look at it before the loop changes anything.
        string valueType = segment.GetValue(2, 1).Trim().ToUpperInvariant();
        for (int f = 1; f <= segment.FieldCount; f++)
        {
            if (segment.Fields[f - 1] is { IsDelimiterField: true } or { Raw.Length: 0 }) continue;
            var action = rules.GetValueOrDefault(f, AnonymizeAction.Remove);
            if (action == AnonymizeAction.ObservationValue) action = ActionForValueType(valueType);
            Apply(segment, f, action, shift, pseudonyms);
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

    private void Apply(Hl7Segment s, int f, AnonymizeAction action, Shifts shift, Pseudonyms pseudonyms)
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
            pseudonyms.CancellationToken.ThrowIfCancellationRequested();
            string[] input = raw.Split(e.ComponentSeparator);
            var output = new string[input.Length];
            for (int c = 1; c <= input.Length; c++)
            {
                string value = e.Unescape(input[c - 1]);
                string? result = value.Trim().Length == 0 ? null
                    : number ? e.Escape(KeepNumber(value))
                    : MapComponent(action, c, value, input, shift, pseudonyms, e);
                output[c - 1] = result ?? string.Empty;
            }
            return string.Join(e.ComponentSeparator, output).TrimEnd(e.ComponentSeparator);
        });
        s.SetRawValue(f, string.Join(e.RepetitionSeparator, repetitions));
    }

    /// <summary>The encoded replacement for one component, or null to remove it.</summary>
    private string? MapComponent(AnonymizeAction action, int c, string value, string[] components, Shifts shift, Pseudonyms pseudonyms, Hl7Encoding e)
    {
        string raw = components[c - 1];

        // Components 1 and 4 are codes; their coding systems are in 3 and 6.
        string system = action is AnonymizeAction.Code or AnonymizeAction.ObservationValue && c is 1 or 4 && components.Length >= c + 2
            ? e.Unescape(components[c + 1])
            : string.Empty;
        string? KeepCode(int maxLength = 40) => IsCode(raw, maxLength, system, e) ? raw : null;

        return (action, c) switch
        {
            (AnonymizeAction.Code or AnonymizeAction.ObservationValue, 1 or 3 or 4 or 6 or 7 or 8) => KeepCode(),

            (AnonymizeAction.Identifier, 1) => e.Escape(pseudonyms.For("id", value)),
            (AnonymizeAction.Identifier, 4 or 5) => KeepCode(),

            (AnonymizeAction.Name, 1) => Pick(Surnames, "surname", value, pseudonyms.Hash),
            (AnonymizeAction.Name, 2) => Pick(GivenNames, "given", value, pseudonyms.Hash),
            (AnonymizeAction.Name, 5) => KeepTitle(value, e),
            (AnonymizeAction.Name, 7) => KeepCode(3),

            (AnonymizeAction.Staff, 1) => e.Escape(pseudonyms.For("id", value)),
            (AnonymizeAction.Staff, 2) => Pick(Surnames, "surname", value, pseudonyms.Hash),
            (AnonymizeAction.Staff, 3) => Pick(GivenNames, "given", value, pseudonyms.Hash),
            (AnonymizeAction.Staff, 6) => KeepTitle(value, e),
            (AnonymizeAction.Staff, 9 or 13) => KeepCode(),
            (AnonymizeAction.Staff, 10) => KeepCode(3),

            (AnonymizeAction.Date, 1) => e.Escape(ShiftDate(value, shift.Clinical)),
            (AnonymizeAction.SentDate, 1) => e.Escape(ShiftDate(value, shift.Sent)),
            (AnonymizeAction.BirthDate, 1) => e.Escape(ShiftDate(value, BirthShift(value, shift, pseudonyms.Hash))),

            (AnonymizeAction.Address, 1) => $"{1 + Number("street", value, 99, pseudonyms.Hash)} {Pick(Surnames, "street", value, pseudonyms.Hash)} STREET",
            (AnonymizeAction.Address, 3) => Pick(Towns, "town", value, pseudonyms.Hash),
            (AnonymizeAction.Address, 4 or 6 or 7) => KeepCode(3),
            (AnonymizeAction.Address, 5) => PostcodeArea(value),

            (AnonymizeAction.Phone, 1 or 4 or 12) => value.Contains('@', StringComparison.Ordinal)
                ? e.Escape($"user{Hex("email", value, 12, pseudonyms.Hash)}@example.invalid")
                : c == 4 ? null : Phone(value, pseudonyms, e),
            (AnonymizeAction.Phone, 2 or 3) => KeepCode(10),
            (AnonymizeAction.Phone, 5 or 6 or 7 or 8) => Phone(value, pseudonyms, e),
            _ => null,
        };
    }

    /// <summary>A title such as MR or DR. Written again from the trimmed text: trimming can hide a character that may not be written raw.</summary>
    private static string? KeepTitle(string value, Hl7Encoding e) =>
        Titles.Contains(value.Trim().TrimEnd('.')) ? e.Escape(value.Trim()) : null;

    /// <summary>The pseudonyms of one message. A repeated value is worked out once.</summary>
    private sealed class Pseudonyms(KeyedHash hash, CancellationToken cancellationToken)
    {
        private readonly Dictionary<(string Purpose, string Value), string> _known = [];

        public KeyedHash Hash => hash;

        public CancellationToken CancellationToken => cancellationToken;

        public string For(string purpose, string value)
        {
            value = value.Trim();
            if (_known.TryGetValue((purpose, value), out string? pseudonym)) return pseudonym;
            if (_known.Count == MaxPseudonyms)
                throw new Hl7Exception($"The message has more than {MaxPseudonyms:N0} different identifiers and phone numbers, so it was not fully anonymised.");
            // Systems differ in how they pad an identifier and in its case, so neither may change who it belongs to.
            string upper = value.ToUpperInvariant();
            string mapped = ShapePermutation.Map(hash, purpose, upper);
            if (mapped.Length == value.Length && upper != value)
                mapped = string.Create(mapped.Length, (mapped, value), static (span, s) =>
                {
                    for (int i = 0; i < span.Length; i++) span[i] = char.IsAsciiLetterLower(s.value[i]) ? char.ToLowerInvariant(s.mapped[i]) : s.mapped[i];
                });
            return _known[(purpose, value)] = mapped;
        }
    }

    private static readonly SearchValues<char> CodeCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._:+/*%[]{}<>=#()-");

    /// <summary>
    /// Short, without spaces and without a long number, in every sub-component.
    /// </summary>
    private static bool IsCode(string raw, int maxLength, string system, Hl7Encoding e)
    {
        if (raw.Length > maxLength * 3) return false;
        if (!raw.Contains(e.SubComponentSeparator)) return IsCodePart(raw);
        foreach (string part in raw.Split(e.SubComponentSeparator))
        {
            if (!IsCodePart(part)) return false;
        }
        return true;

        bool IsCodePart(string part)
        {
            string sub = e.Unescape(part);
            return sub.Length <= maxLength && !sub.AsSpan().ContainsAnyExcept(CodeCharacters)
                && !LooksPersonal(sub) && (!HasLongNumber(sub) || IsKnownLongCode(sub, system));
        }
    }

    /// <summary>
    /// A date written with a month name (<c>3-MAR-1980</c>), a date with separators (<c>12/3/1980</c>, <c>12-03-80</c>) or a UK
    /// National Insurance number.
    /// </summary>
    private static bool LooksPersonal(string value)
    {
        // Nearly every code can be passed without the patterns: each of them needs digits, and three letters or two separators.
        if (!value.AsSpan().ContainsAnyInRange('0', '9')) return false;
        if (value.Count(char.IsAsciiLetter) < 3 && value.AsSpan().CountAny('-', '.', '/', '_') < 2) return false;

        if (OidRegex().IsMatch(value) || Guid.TryParseExact(value, "D", out _)) return false;
        if (NamedDateRegex().IsMatch(value) || NationalInsuranceRegex().IsMatch(value)) return true;
        var m = SeparatedDateRegex().Match(value);
        if (!m.Success) return false;
        string[] parts = [m.Groups[1].Value, m.Groups[3].Value, m.Groups[4].Value];
        int year = Array.FindIndex(parts, p => p.Length == 4);
        // Three short numbers can also be a version or a section, such as 2.5.1. With slashes, or two digits each, they are a date.
        if (year < 0) return (m.Groups[2].Value == "/" || parts.All(p => p.Length == 2)) && IsDayAndMonth(parts[0], parts[1]) | IsDayAndMonth(parts[1], parts[2]);
        if (year == 1 || parts.Count(p => p.Length == 4) > 1 || Number(parts[year]) is < 1800 or > 2199) return false;
        return year == 0 ? IsDayAndMonth(parts[1], parts[2]) : IsDayAndMonth(parts[0], parts[1]);

        static int Number(string s) => int.Parse(s, CultureInfo.InvariantCulture);
        static bool IsDayAndMonth(string a, string b) => (Number(a), Number(b)) is ( >= 1 and <= 12, >= 1 and <= 31) or ( >= 1 and <= 31, >= 1 and <= 12);
    }

    [GeneratedRegex(@"([0-9]{1,4}[^A-Z0-9]*(JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC)[A-Z]*[^A-Z0-9]*[0-9]{1,4}|(JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|OCT|NOV|DEC)[A-Z]*[^A-Z0-9]*[0-9]{1,2}[^A-Z0-9]+([0-9]{4}|[0-9]{2}))(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedDateRegex();

    [GeneratedRegex(@"(?<![0-9])([0-9]{4}|[0-9]{1,2})([-./_])([0-9]{1,2})\2([0-9]{4}|[0-9]{1,2})(?![0-9])")]
    private static partial Regex SeparatedDateRegex();

    [GeneratedRegex(@"^[A-Z]{2}[0-9]{6}[A-D]\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NationalInsuranceRegex();

    // Five parts or more (or a well-known start), none with a leading zero or as long as a patient number, so that dotted phone
    // numbers and identifiers added to an OID do not count.
    [GeneratedRegex(@"^(([01]\.[1-3]?[0-9]|2\.[1-9]?[0-9]{1,2})(\.(0|[1-9][0-9]{0,6})){3,}|1\.(2\.(826|840)|3\.6)(\.(0|[1-9][0-9]{0,6}))+)\z")]
    private static partial Regex OidRegex();

    /// <summary>
    /// Eight or more digits, ignoring punctuation between them: more likely a date, patient number or phone number than a
    /// code. OIDs and UUIDs, which name coding systems and organisations, do not count.
    /// </summary>
    private static bool HasLongNumber(string value)
    {
        int digits = 0;
        foreach (char ch in value)
        {
            if (char.IsAsciiDigit(ch)) digits++;
            else if (char.IsAsciiLetter(ch)) digits = 0;
            if (digits == 8) return !OidRegex().IsMatch(value) && !Guid.TryParseExact(value, "D", out _);
        }
        return false;
    }

    /// <summary>
    /// Coding systems whose codes really are long numbers. SNOMED CT codes (which dm+d uses too) carry a check digit, so
    /// other numbers sent under that name are still caught.
    /// </summary>
    private static bool IsKnownLongCode(string value, string system)
    {
        string name = string.Concat(system.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();
        if (name == "NDC") return value.Count(char.IsAsciiDigit) is 10 or 11;
        bool snomed = name.StartsWith("SCT", StringComparison.Ordinal) || name.StartsWith("SNM", StringComparison.Ordinal)
            || name.StartsWith("DMD", StringComparison.Ordinal) || name.Contains("SNOMED", StringComparison.Ordinal)
            || name == "2168401113883696";
        return snomed && SnomedId.IsValid(value);
    }

    [GeneratedRegex(@"^(<|>|<=|>=|=|<>|-|/|:|\+|[+-]?[0-9]{0,7}(\.[0-9]{1,8})?|[0-9]{4,6}\.[0-9]{1,4})\z")]
    private static partial Regex NumberRegex();

    /// <summary>A measurement. Eight or more digits before the decimal point is more likely an ID, phone number or date.</summary>
    private static string? KeepNumber(string value) => NumberRegex().IsMatch(value.Trim()) ? value.Trim() : null;

    /// <summary>Only the characters of a phone number are kept, with new digits; words are removed.</summary>
    private static string? Phone(string value, Pseudonyms pseudonyms, Hl7Encoding e)
    {
        string phone = string.Concat(value.Where(ch => char.IsAsciiDigit(ch) || ch is '+' or '(' or ')' or '-' or ' ' or '.')).Trim();
        return phone.Any(char.IsAsciiDigit) ? e.Escape(pseudonyms.For("phone", phone)) : null;
    }

    private static string Pick(string[] list, string purpose, string value, KeyedHash hash) =>
        list[Number(purpose, value.Trim().ToUpperInvariant(), list.Length, hash)];

    private static int Number(string purpose, string value, int max, KeyedHash hash)
    {
        Span<byte> mac = stackalloc byte[KeyedHash.Size];
        hash.Compute(purpose, default, value, mac);
        return (int)(BitConverter.ToUInt32(mac) % (uint)max);
    }

    private static string Hex(string purpose, string value, int length, KeyedHash hash)
    {
        Span<byte> mac = stackalloc byte[KeyedHash.Size];
        hash.Compute(purpose, default, value.Trim().ToLowerInvariant(), mac);
        return Convert.ToHexStringLower(mac)[..length];
    }

    /// <summary>Moves yyyy[MM[dd[time]]], keeping precision; anything that is not a valid HL7 date is removed.</summary>
    private static string? ShiftDate(string value, int days)
    {
        string v = value.Trim();
        if (!Hl7DateTime.IsValid(v)) return null;
        int digits = v.AsSpan().IndexOfAnyExceptInRange('0', '9');
        digits = Math.Min(digits < 0 ? v.Length : digits, 8);

        int Number(int at, int length) => int.Parse(v.AsSpan(at, length), NumberStyles.None, CultureInfo.InvariantCulture);
        var date = new DateOnly(Number(0, 4), digits >= 6 ? Number(4, 2) : 1, digits >= 8 ? Number(6, 2) : 1);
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
