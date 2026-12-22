using System.Text.RegularExpressions;

namespace Hl7Lib.Validation;

public enum ValidationSeverity
{
    Warning,
    Error,
}

/// <summary>
/// One validation problem. <see cref="Location"/> is a path such as <c>PID-3</c>; the description never
/// includes field values, so results can be logged without exposing patient data.
/// </summary>
public sealed record ValidationIssue(ValidationSeverity Severity, string Location, string Code, string Description)
{
    public override string ToString() => $"{Severity} {Location} [{Code}]: {Description}";
}

public sealed class ValidationResult
{
    public static ValidationResult Success { get; } = new([]);

    public ValidationResult(IReadOnlyList<ValidationIssue> issues) => Issues = issues;

    public IReadOnlyList<ValidationIssue> Issues { get; }

    public bool HasErrors => Issues.Any(i => i.Severity == ValidationSeverity.Error);

    public bool HasWarnings => Issues.Any(i => i.Severity == ValidationSeverity.Warning);

    /// <summary>True when there are no errors (warnings are allowed).</summary>
    public bool IsValid => !HasErrors;

    public static ValidationResult Combine(params ValidationResult[] results) =>
        new(results.SelectMany(r => r.Issues).ToList());

    public override string ToString() =>
        Issues.Count == 0 ? "Valid" : string.Join(Environment.NewLine, Issues);
}

/// <summary>Checks a message and reports problems. Implementations must be thread-safe.</summary>
public interface IHl7Validator
{
    ValidationResult Validate(Hl7Message message);
}

/// <summary>
/// Level 1 checks that every message should pass: MSH first, valid segment IDs, and the
/// MSH fields needed to route and identify a message.
/// </summary>
public sealed partial class StructuralValidator : IHl7Validator
{
    public static StructuralValidator Instance { get; } = new();

    private static readonly HashSet<string> KnownVersions =
        ["2.1", "2.2", "2.3", "2.3.1", "2.4", "2.5", "2.5.1", "2.6", "2.7", "2.7.1", "2.8", "2.8.1", "2.8.2", "2.9", "2.9.1"];

    [GeneratedRegex(@"^[A-Z][A-Z0-9]{2}\z")]
    private static partial Regex SegmentIdRegex();

    public ValidationResult Validate(Hl7Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var issues = new List<ValidationIssue>();
        void Error(string loc, string code, string text) => issues.Add(new(ValidationSeverity.Error, loc, code, text));
        void Warn(string loc, string code, string text) => issues.Add(new(ValidationSeverity.Warning, loc, code, text));

        if (message.Segments.Count == 0 || message.Segments[0].Name != "MSH")
        {
            Error("MSH", "MSH_FIRST", "The first segment must be MSH.");
            return new ValidationResult(issues);
        }

        for (int i = 0; i < message.Segments.Count; i++)
        {
            string name = message.Segments[i].Name;
            if (!SegmentIdRegex().IsMatch(name))
                Error($"segment {i + 1}", "SEGMENT_ID", "Segment IDs must be 3 upper-case letters or digits, starting with a letter.");
            else if (i > 0 && name == "MSH")
                Error($"segment {i + 1}", "MSH_REPEATED", "A message can contain only one MSH segment.");
            else if (Hl7Segment.IsBatchName(name))
                Error($"segment {i + 1}", "BATCH_SEGMENT", "Batch file segments (FHS, BHS, BTS, FTS) cannot be inside a message.");
        }

        var msh = message.Header;
        if (!msh.HasContent(9, 1)) Error("MSH-9-1", "REQUIRED", "Message code (MSH-9-1) is required.");
        if (msh.GetValue(9, 2).Length == 0 && msh.GetValue(9, 1) != "ACK")
            Warn("MSH-9-2", "RECOMMENDED", "Trigger event (MSH-9-2) is missing.");
        if (!msh.HasContent(10)) Error("MSH-10", "REQUIRED", "Message control ID (MSH-10) is required.");
        if (!msh.HasContent(11, 1)) Error("MSH-11", "REQUIRED", "Processing ID (MSH-11) is required.");
        if (msh.GetValue(7, 1).Length == 0) Warn("MSH-7", "RECOMMENDED", "Message date/time (MSH-7) is missing.");
        else if (!Hl7DateTime.IsValid(msh.GetValue(7, 1))) Error("MSH-7", "FORMAT", "Message date/time (MSH-7) is not a valid HL7 date/time.");

        string version = msh.GetValue(12, 1);
        if (!msh.HasContent(12, 1)) Error("MSH-12", "REQUIRED", "Version ID (MSH-12) is required.");
        else if (!KnownVersions.Contains(version)) Warn("MSH-12", "VERSION", "Version ID (MSH-12) is not a known HL7 v2 version.");

        return new ValidationResult(issues);
    }
}

/// <summary>Checks HL7 DT/DTM/TS values: YYYY[MM[DD[HH[MM[SS[.S[S[S[S]]]]]]]]][+/-ZZZZ].</summary>
public static partial class Hl7DateTime
{
    [GeneratedRegex(@"^(?<y>[0-9]{4})((?<mo>[0-9]{2})((?<d>[0-9]{2})((?<h>[0-9]{2})((?<mi>[0-9]{2})((?<s>[0-9]{2})(\.[0-9]{1,4})?)?)?)?)?)?([+-][0-9]{4})?\z")]
    private static partial Regex DateTimeRegex();

    public static bool IsValid(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        var m = DateTimeRegex().Match(value);
        if (!m.Success) return false;

        static int N(Group g, int fallback) => g.Success ? int.Parse(g.Value, System.Globalization.CultureInfo.InvariantCulture) : fallback;
        int month = N(m.Groups["mo"], 1), day = N(m.Groups["d"], 1);
        int hour = N(m.Groups["h"], 0), minute = N(m.Groups["mi"], 0), second = N(m.Groups["s"], 0);
        int year = N(m.Groups["y"], 1);
        if (year < 1 || month is < 1 or > 12) return false;
        if (day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
        return hour <= 23 && minute <= 59 && second <= 59;
    }
}
