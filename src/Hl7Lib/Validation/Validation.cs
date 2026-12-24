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
    /// <summary>
    /// The most problems the built-in checks and rules list for one message: 25. An issue with the code <c>MORE_ISSUES</c>
    /// then says how many more there are.
    /// </summary>
    public const int MaxIssues = 25;

    public static ValidationResult Success { get; } = new([]);

    public ValidationResult(IReadOnlyList<ValidationIssue> issues) => Issues = issues ?? throw new ArgumentNullException(nameof(issues));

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

/// <summary>
/// Collects the problems of one message, up to a limit: a small hostile message could otherwise produce so many that they
/// fill the memory or the quarantine disk. The first of each code is always kept.
/// </summary>
internal sealed class IssueList
{
    private readonly List<ValidationIssue> _issues = [];
    private readonly HashSet<string> _codes = new(StringComparer.Ordinal);
    private int _left;
    private bool _errorLeft;

    public void Add(ValidationIssue issue)
    {
        if (_codes.Add(issue.Code) || _issues.Count < ValidationResult.MaxIssues)
        {
            _issues.Add(issue);
            return;
        }
        _left++;
        _errorLeft |= issue.Severity == ValidationSeverity.Error;
    }

    public ValidationResult ToResult()
    {
        if (_issues.Count == 0) return ValidationResult.Success; // most messages: the results of a whole run stay in memory
        if (_left > 0)
            _issues.Add(new(_errorLeft ? ValidationSeverity.Error : ValidationSeverity.Warning, "message", "MORE_ISSUES", $"{_left:N0} more problem(s) are not listed."));
        return new ValidationResult(_issues);
    }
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
public sealed class StructuralValidator : IHl7Validator
{
    public static StructuralValidator Instance { get; } = new();

    private static readonly HashSet<string> KnownVersions =
        ["2.1", "2.2", "2.3", "2.3.1", "2.4", "2.5", "2.5.1", "2.6", "2.7", "2.7.1", "2.8", "2.8.1", "2.8.2", "2.9", "2.9.1"];

    private static bool IsSegmentId(string name) =>
        name.Length == 3 && char.IsAsciiLetterUpper(name[0])
        && (char.IsAsciiLetterUpper(name[1]) || char.IsAsciiDigit(name[1])) && (char.IsAsciiLetterUpper(name[2]) || char.IsAsciiDigit(name[2]));

    /// <summary>Anything else would match no rules, so the message would pass without the checks meant for its type.</summary>
    private static bool IsTypePart(string value) => value.Trim().All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    public ValidationResult Validate(Hl7Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var issues = new IssueList();
        Check(message, issues);
        return issues.ToResult();
    }

    internal static void Check(Hl7Message message, IssueList issues)
    {
        void Error(string loc, string code, string text) => issues.Add(new(ValidationSeverity.Error, loc, code, text));
        void Warn(string loc, string code, string text) => issues.Add(new(ValidationSeverity.Warning, loc, code, text));

        if (message.Segments.Count == 0 || message.Segments[0].Name != "MSH")
        {
            Error("MSH", "MSH_FIRST", "The first segment must be MSH.");
            return;
        }

        for (int i = 0; i < message.Segments.Count; i++)
        {
            string name = message.Segments[i].Name;
            if (!IsSegmentId(name))
                Error($"segment {i + 1}", "SEGMENT_ID", "Segment IDs must be 3 upper-case letters or digits, starting with a letter.");
            else if (i > 0 && name == "MSH")
                Error($"segment {i + 1}", "MSH_REPEATED", "A message can contain only one MSH segment.");
            else if (Hl7Segment.IsBatchName(name))
                Error($"segment {i + 1}", "BATCH_SEGMENT", "Batch file segments (FHS, BHS, BTS, FTS) cannot be inside a message.");
        }

        var msh = message.Header;
        if (!msh.HasContent(9, 1)) Error("MSH-9-1", "REQUIRED", "Message code (MSH-9-1) is required.");
        else if (!IsTypePart(msh.GetValue(9, 1)) || !IsTypePart(msh.GetValue(9, 2)))
            Error("MSH-9", "FORMAT", "The message type (MSH-9) may only hold letters, digits and underscores.");
        if (msh.GetValue(9, 2).Length == 0 && msh.GetValue(9, 1) != "ACK")
            Warn("MSH-9-2", "RECOMMENDED", "Trigger event (MSH-9-2) is missing.");
        if (!msh.HasContent(10)) Error("MSH-10", "REQUIRED", "Message control ID (MSH-10) is required.");
        if (!msh.HasContent(11, 1)) Error("MSH-11", "REQUIRED", "Processing ID (MSH-11) is required.");
        if (msh.GetValue(7, 1).Length == 0) Warn("MSH-7", "RECOMMENDED", "Message date/time (MSH-7) is missing.");
        else if (!Hl7DateTime.IsValid(msh.GetValue(7, 1))) Error("MSH-7", "FORMAT", "Message date/time (MSH-7) is not a valid HL7 date/time.");

        string version = msh.GetValue(12, 1);
        if (!msh.HasContent(12, 1)) Error("MSH-12", "REQUIRED", "Version ID (MSH-12) is required.");
        else if (!KnownVersions.Contains(version)) Warn("MSH-12", "VERSION", "Version ID (MSH-12) is not a known HL7 v2 version.");
    }
}

/// <summary>Checks HL7 DT/DTM/TS values: YYYY[MM[DD[HH[MM[SS[.S[S[S[S]]]]]]]]][+/-ZZZZ].</summary>
public static class Hl7DateTime
{
    public static bool IsValid(string? value)
    {
        var text = value.AsSpan();
        int digits = CountDigits(text);
        if (digits is not (4 or 6 or 8 or 10 or 12 or 14)) return false;

        var rest = text[digits..];
        if (digits == 14 && rest is ['.', ..])
        {
            int fraction = CountDigits(rest[1..]);
            if (fraction is < 1 or > 4) return false;
            rest = rest[(fraction + 1)..];
        }
        if (!rest.IsEmpty && !(rest is ['+' or '-', _, _, _, _] && CountDigits(rest[1..]) == 4 && Pair(rest, 1) <= 14 && Pair(rest, 3) <= 59)) return false;

        int year = Pair(text, 0) * 100 + Pair(text, 2);
        int month = digits >= 6 ? Pair(text, 4) : 1, day = digits >= 8 ? Pair(text, 6) : 1;
        if (year < 1 || month is < 1 or > 12) return false;
        if (day < 1 || day > DateTime.DaysInMonth(year, month)) return false;
        return (digits < 10 || Pair(text, 8) <= 23) && (digits < 12 || Pair(text, 10) <= 59) && (digits < 14 || Pair(text, 12) <= 59);
    }

    private static int CountDigits(ReadOnlySpan<char> text)
    {
        int other = text.IndexOfAnyExceptInRange('0', '9');
        return other < 0 ? text.Length : other;
    }

    private static int Pair(ReadOnlySpan<char> digits, int at) => (digits[at] - '0') * 10 + (digits[at + 1] - '0');
}
