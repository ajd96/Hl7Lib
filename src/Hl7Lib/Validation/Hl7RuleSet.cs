using System.Text.RegularExpressions;

namespace Hl7Lib.Validation;

/// <summary>
/// Level 2 validation: your own rules, grouped by message type.
/// <code>
/// var rules = new Hl7RuleSet()
///     .ForAllMessages().RequireSegment("PID")
///     .ForMessageType("ADT^A01").RequireSegment("PV1").RequireField("PID-3")
///         .AllowedValues("PID-8", "M", "F", "O", "U");
/// </code>
/// Build the rule set once, then use it from any number of threads.
/// </summary>
public sealed class Hl7RuleSet : IHl7Validator
{
    private readonly List<MessageTypeRules> _groups = [];

    /// <summary>When true (the default), structural checks run before the rules.</summary>
    public bool IncludeStructuralChecks { get; set; } = true;

    /// <summary>
    /// Starts a group of rules for a message type: <c>ADT^A01</c> (code and trigger),
    /// <c>ADT</c> (any ADT message) or <c>*</c> (all messages).
    /// </summary>
    public MessageTypeRules ForMessageType(string messageType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageType);
        var group = new MessageTypeRules(this, messageType.Trim());
        _groups.Add(group);
        return group;
    }

    public MessageTypeRules ForAllMessages() => ForMessageType("*");

    public ValidationResult Validate(Hl7Message message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var issues = new List<ValidationIssue>();
        if (IncludeStructuralChecks) issues.AddRange(StructuralValidator.Instance.Validate(message).Issues);

        string code = message.Header.GetValue(9, 1);
        string trigger = message.Header.GetValue(9, 2);
        foreach (var group in _groups.Where(g => g.AppliesTo(code, trigger)))
            group.Check(message, issues);

        return new ValidationResult(issues);
    }
}

/// <summary>
/// The rules for one message type. Methods return this object so rules can be chained; the end of a chain
/// can be used directly as the rule set (it converts implicitly, or use <see cref="RuleSet"/>).
/// </summary>
public sealed class MessageTypeRules : IHl7Validator
{
    private readonly Hl7RuleSet _owner;
    private readonly string _code;
    private readonly string? _trigger;
    private readonly List<Action<Hl7Message, List<ValidationIssue>>> _rules = [];

    internal MessageTypeRules(Hl7RuleSet owner, string messageType)
    {
        _owner = owner;
        string[] parts = messageType.Split('^', 2);
        _code = parts[0];
        _trigger = parts.Length > 1 ? parts[1] : null;
    }

    public string MessageType => _trigger is null ? _code : $"{_code}^{_trigger}";

    /// <summary>The rule set this group belongs to.</summary>
    public Hl7RuleSet RuleSet => _owner;

    public static implicit operator Hl7RuleSet(MessageTypeRules rules) => rules?._owner!;

    public Hl7RuleSet ToHl7RuleSet() => _owner;

    /// <summary>Validates with the whole rule set (all groups), not just this group.</summary>
    public ValidationResult Validate(Hl7Message message) => _owner.Validate(message);

    /// <summary>Starts another group (lets you keep chaining from the rule set).</summary>
    public MessageTypeRules ForMessageType(string messageType) => _owner.ForMessageType(messageType);

    public MessageTypeRules ForAllMessages() => _owner.ForAllMessages();

    internal bool AppliesTo(string code, string trigger) =>
        _code == "*" || (_code == code && (_trigger is null || _trigger == trigger));

    internal void Check(Hl7Message message, List<ValidationIssue> issues)
    {
        foreach (var rule in _rules)
        {
            try
            {
                rule(message, issues);
            }
            catch (RegexMatchTimeoutException)
            {
                issues.Add(new(ValidationSeverity.Error, "message", "PATTERN_TIMEOUT", "A pattern rule took too long to check and was stopped."));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A bug in a custom rule fails this message instead of stopping a whole batch.
                issues.Add(new(ValidationSeverity.Error, "message", "RULE_ERROR", $"A validation rule failed with {ex.GetType().Name}."));
            }
        }
    }

    /// <summary>The message must contain at least <paramref name="minOccurs"/> (and at most <paramref name="maxOccurs"/>) of a segment.</summary>
    public MessageTypeRules RequireSegment(string name, int minOccurs = 1, int? maxOccurs = null)
    {
        _rules.Add((msg, issues) =>
        {
            int count = msg.GetSegments(name).Count();
            if (count < minOccurs)
                issues.Add(new(ValidationSeverity.Error, name, "SEGMENT_REQUIRED",
                    minOccurs == 1 ? $"Segment {name} is required." : $"Segment {name} must appear at least {minOccurs} times."));
            if (maxOccurs is { } max && count > max)
                issues.Add(new(ValidationSeverity.Error, name, "SEGMENT_MAX", $"Segment {name} may appear at most {max} times."));
        });
        return this;
    }

    /// <summary>The message must not contain a segment.</summary>
    public MessageTypeRules ForbidSegment(string name)
    {
        _rules.Add((msg, issues) =>
        {
            if (msg.HasSegment(name))
                issues.Add(new(ValidationSeverity.Error, name, "SEGMENT_FORBIDDEN", $"Segment {name} is not allowed in this message type."));
        });
        return this;
    }

    /// <summary>Segments, where present, must appear in this order (other segments may sit between them).</summary>
    public MessageTypeRules SegmentOrder(params string[] names)
    {
        _rules.Add((msg, issues) =>
        {
            int last = -1;
            foreach (var seg in msg.Segments)
            {
                int pos = Array.IndexOf(names, seg.Name);
                if (pos < 0) continue;
                if (pos < last)
                {
                    issues.Add(new(ValidationSeverity.Error, seg.Name, "SEGMENT_ORDER",
                        $"Segment {seg.Name} is out of order; expected order is {string.Join(", ", names)}."));
                    return;
                }
                last = pos;
            }
        });
        return this;
    }

    /// <summary>The value at the path must not be empty, in every occurrence of the segment.</summary>
    public MessageTypeRules RequireField(string path, ValidationSeverity severity = ValidationSeverity.Error) =>
        FieldRule(path, "REQUIRED", severity, v => v.Length > 0, p => $"{p} is required.", checkEmpty: true);

    /// <summary>Where present, the value must be one of the allowed values.</summary>
    public MessageTypeRules AllowedValues(string path, params string[] allowed)
    {
        var set = new HashSet<string>(allowed, StringComparer.Ordinal);
        return FieldRule(path, "VALUE_NOT_ALLOWED", ValidationSeverity.Error, set.Contains,
            p => $"{p} must be one of: {string.Join(", ", allowed)}.");
    }

    /// <summary>Where present, the value must be no longer than <paramref name="maxLength"/> characters.</summary>
    public MessageTypeRules MaxLength(string path, int maxLength, ValidationSeverity severity = ValidationSeverity.Error) =>
        FieldRule(path, "MAX_LENGTH", severity, v => v.Length <= maxLength, p => $"{p} is longer than {maxLength} characters.");

    /// <summary>Where present, the value must match a regular expression.</summary>
    public MessageTypeRules Matches(string path, string pattern, string? description = null)
    {
        var regex = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return FieldRule(path, "PATTERN", ValidationSeverity.Error, regex.IsMatch,
            p => description is null ? $"{p} does not have the expected format." : $"{p}: {description}");
    }

    /// <summary>Where present, the value must be an HL7 date or date/time (YYYYMMDD[HHMM[SS]]...).</summary>
    public MessageTypeRules IsDateTime(string path) =>
        FieldRule(path, "FORMAT", ValidationSeverity.Error, Hl7DateTime.IsValid, p => $"{p} is not a valid HL7 date/time.");

    /// <summary>A custom check on the whole message. Return null when valid, or a description of the problem.</summary>
    public MessageTypeRules Custom(string location, Func<Hl7Message, string?> check, ValidationSeverity severity = ValidationSeverity.Error)
    {
        ArgumentNullException.ThrowIfNull(check);
        _rules.Add((msg, issues) =>
        {
            if (check(msg) is { } problem) issues.Add(new(severity, location, "CUSTOM", problem));
        });
        return this;
    }

    private MessageTypeRules FieldRule(string path, string code, ValidationSeverity severity,
        Func<string, bool> isValid, Func<string, string> describe, bool checkEmpty = false)
    {
        var p = Hl7Path.Parse(path); // fail fast on a bad path when the rules are built
        _rules.Add((msg, issues) =>
        {
            var segments = p.SegmentOccurrence > 1
                ? [msg.GetSegment(p.SegmentName, p.SegmentOccurrence)]
                : msg.GetSegments(p.SegmentName).ToArray<Hl7Segment?>();
            int n = 0;
            foreach (var seg in segments)
            {
                n++;
                if (seg is null) continue;
                string value = seg.GetValue(p.Field, p.Component, p.SubComponent, p.Repetition);
                if (!checkEmpty && value.Length == 0) continue;
                if (!isValid(value))
                {
                    string loc = segments.Length > 1 ? $"{p.SegmentName}[{n}]{p.ToString()[3..]}" : p.ToString();
                    issues.Add(new(severity, loc, code, describe(loc)));
                }
            }
        });
        return this;
    }
}
