using System.Diagnostics;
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
    /// <c>ADT</c> or <c>ADT^*</c> (any ADT message), <c>*^A01</c> (that trigger with any code) or <c>*</c> (all messages).
    /// Upper and lower case are the same. A third part, as in <c>ADT^A01^ADT_A01</c>, is accepted but not compared.
    /// </summary>
    /// <exception cref="ArgumentException">The text is not a message type, so its rules would never run.</exception>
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
        var issues = new IssueList();
        if (IncludeStructuralChecks) StructuralValidator.Check(message, issues);

        // The first sub-component: a stray & must not stop the rules for the type from running.
        string code = message.Header.GetValue(9, 1, 1).Trim();
        string trigger = message.Header.GetValue(9, 2, 1).Trim();
        foreach (var group in _groups.Where(g => g.AppliesTo(code, trigger)))
            group.Check(message, issues);

        return issues.ToResult();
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
    private readonly List<Action<Hl7Message, IssueList>> _rules = [];

    internal MessageTypeRules(Hl7RuleSet owner, string messageType)
    {
        _owner = owner;
        string[] parts = messageType.Split('^', StringSplitOptions.TrimEntries);
        if (parts.Length > 3 || !IsPart(parts[0]) || (parts.Length > 1 && !IsPart(parts[1])))
            throw new ArgumentException(
                $"'{messageType}' is not a message type, so its rules would never run. Use a form such as ADT^A01, ADT or *.", nameof(messageType));
        _code = parts[0];
        _trigger = parts.Length > 1 && parts[1] != "*" ? parts[1] : null;
    }

    /// <summary>Letters and digits, or *. A structure name such as ADT_A01 covers several triggers, so it is refused.</summary>
    private static bool IsPart(string part) => part == "*" || (part.Length > 0 && part.All(char.IsAsciiLetterOrDigit));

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
        (_code == "*" || _code.Equals(code, StringComparison.OrdinalIgnoreCase))
        && (_trigger is null || _trigger.Equals(trigger, StringComparison.OrdinalIgnoreCase));

    internal void Check(Hl7Message message, IssueList issues)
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
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A bug in a custom rule fails this message instead of stopping a whole batch.
                issues.Add(new(ValidationSeverity.Error, "message", "RULE_ERROR", $"A validation rule failed with {ex.GetType().Name}."));
            }
        }
    }

    /// <summary>In upper case, as in messages. A name no segment can have is refused, because its rule would silently do nothing.</summary>
    private static string SegmentName(string name) =>
        name is { Length: 3 } && name.All(char.IsAsciiLetterOrDigit) ? name.ToUpperInvariant()
            : throw new ArgumentException($"'{name}' is not a segment name, such as PID.", nameof(name));

    /// <summary>The message must contain at least <paramref name="minOccurs"/> (and at most <paramref name="maxOccurs"/>) of a segment.</summary>
    public MessageTypeRules RequireSegment(string name, int minOccurs = 1, int? maxOccurs = null)
    {
        name = SegmentName(name);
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
        name = SegmentName(name);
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
        names = [.. names.Select(SegmentName)];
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

    /// <summary>
    /// The value at the path must be present in every occurrence of the segment. Delimiters on their own (<c>^^^</c>) and
    /// the HL7 delete marker (<c>""</c>) do not count as a value. When the path names a component but no repetition, at
    /// least one repetition must have it.
    /// </summary>
    /// <param name="path">For example <c>PID-3</c> or <c>PID-3-1</c>.</param>
    /// <param name="severity">Default: error.</param>
    /// <param name="onlyIfSegmentPresent">
    /// Default false: a message without the segment fails too. Set true for optional segments, e.g. "when there is an
    /// OBX, it needs OBX-11".
    /// </param>
    public MessageTypeRules RequireField(string path, ValidationSeverity severity = ValidationSeverity.Error, bool onlyIfSegmentPresent = false)
    {
        var p = Hl7Path.Parse(path);
        _rules.Add((msg, issues) =>
        {
            var segments = SegmentsFor(msg, p);
            if (segments.Count == 0 && !onlyIfSegmentPresent)
                issues.Add(new(severity, p.ToString(), "REQUIRED", $"{p} is required, but the message has no such segment."));
            for (int i = 0; i < segments.Count; i++)
            {
                bool found = false;
                foreach (var raw in new RawValues(segments[i], p))
                {
                    found = Hl7Segment.HasContent(raw, segments[i].Encoding);
                    if (found) break;
                }
                if (found) continue;
                string loc = Location(p, i, segments.Count);
                issues.Add(new(severity, loc, "REQUIRED", $"{loc} is required."));
            }
        });
        return this;
    }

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

    /// <summary>The longest one pattern rule may take on one message, over all its values.</summary>
    private static readonly TimeSpan MaxPatternTime = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Where present, the value must match a regular expression. As with the other value rules, a path that names a
    /// component but no repetition checks every repetition.
    /// </summary>
    public MessageTypeRules Matches(string path, string pattern, string? description = null)
    {
        Regex regex;
        try
        {
            // This engine's time grows in line with the text, whatever the pattern.
            regex = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, MaxPatternTime);
        }
        catch (NotSupportedException)
        {
            regex = new Regex(pattern, RegexOptions.CultureInvariant, MaxPatternTime); // look-arounds, back-references...
        }

        // In .NET, $ also matches just before a final line feed, so "123\n" would pass ^\d+$. A line feed can arrive as
        // \X0A\, so values ending in one must still match when it is not the last character.
        bool IsMatch(string v) => regex.IsMatch(v) && (!v.EndsWith('\n') || regex.IsMatch(v + '\u0001'));
        return FieldRule(path, "PATTERN", ValidationSeverity.Error, IsMatch,
            p => description is null ? $"{p} does not have the expected format." : $"{p}: {description}", MaxPatternTime);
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
        Func<string, bool> isValid, Func<string, string> describe, TimeSpan? maxTime = null)
    {
        var p = Hl7Path.Parse(path); // fail fast on a bad path when the rules are built
        _rules.Add((msg, issues) =>
        {
            long checking = 0;
            var segments = SegmentsFor(msg, p);
            for (int i = 0; i < segments.Count; i++)
            {
                var seg = segments[i];
                foreach (var raw in new RawValues(seg, p))
                {
                    if (raw.IsEmpty || Hl7Segment.IsDeleteMarker(raw)) continue; // no value
                    string value = seg.Plain(raw.ToString());
                    if (value.Length == 0) continue;
                    bool valid;
                    if (maxTime is { } max)
                    {
                        long start = Stopwatch.GetTimestamp();
                        valid = isValid(value);
                        checking += Stopwatch.GetTimestamp() - start;
                        if (Stopwatch.GetElapsedTime(0, checking) > max) throw new RegexMatchTimeoutException();
                    }
                    else
                    {
                        valid = isValid(value);
                    }
                    if (valid) continue;
                    string loc = Location(p, i, segments.Count);
                    issues.Add(new(severity, loc, code, describe(loc)));
                    break; // one issue per field is enough
                }
            }
        });
        return this;
    }

    private static List<Hl7Segment> SegmentsFor(Hl7Message msg, Hl7Path p) =>
        !p.NamesOccurrence ? [.. msg.GetSegments(p.SegmentName)]
        : msg.GetSegment(p.SegmentName, p.SegmentOccurrence) is { } one ? [one] : [];

    /// <summary>
    /// How an issue names the segment at a 0-based position among those checked. Only worked out for an issue: most values
    /// have none.
    /// </summary>
    private static string Location(Hl7Path p, int index, int count) =>
        p.NamesOccurrence || count == 1 ? p.ToString() : $"{p.SegmentName}[{index + 1}]{p.ToString()[3..]}";

    /// <summary>
    /// A path such as PID-3-1 names no repetition, so its value in every repetition is returned. A whole field (PID-3), or
    /// a path with its own repetition, is one value.
    /// </summary>
    private ref struct RawValues
    {
        private readonly Hl7Encoding _encoding;
        private readonly Hl7Path _path;
        private readonly bool _everyRepetition;
        private ReadOnlySpan<char> _rest;
        private bool _done;

        public RawValues(Hl7Segment seg, Hl7Path p)
        {
            _encoding = seg.Encoding;
            _path = p;
            _everyRepetition = p.Repetition is null && p.Component is not null;
            _rest = _everyRepetition ? seg.GetRawSpan(p.Field) : seg.GetRawSpan(p.Field, p.Component, p.SubComponent, p.Repetition);
        }

        public ReadOnlySpan<char> Current { get; private set; }

        public readonly RawValues GetEnumerator() => this;

        public bool MoveNext()
        {
            if (_done) return false;
            int end = _everyRepetition ? _rest.IndexOf(_encoding.RepetitionSeparator) : -1;
            Current = end < 0 ? _rest : _rest[..end];
            if (_everyRepetition) Current = Hl7Field.SlicePart(Current, _encoding, 1, _path.Component, _path.SubComponent);
            _done = end < 0;
            if (!_done) _rest = _rest[(end + 1)..];
            return true;
        }
    }
}
