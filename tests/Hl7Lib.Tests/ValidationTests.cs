using Hl7Lib.Validation;

namespace Hl7Lib.Tests;

public class ValidationTests
{
    [Fact]
    public void Well_formed_message_passes_structural_checks()
    {
        var result = StructuralValidator.Instance.Validate(Hl7Message.Parse(TestData.AdtA01));
        Assert.True(result.IsValid, result.ToString());
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void Missing_required_msh_fields_are_errors()
    {
        var m = Hl7Message.Parse(TestData.AdtA01);
        m["MSH-10"] = "";
        m["MSH-12"] = "";
        var result = StructuralValidator.Instance.Validate(m);

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Location == "MSH-10" && i.Code == "REQUIRED");
        Assert.Contains(result.Issues, i => i.Location == "MSH-12" && i.Code == "REQUIRED");
    }

    [Fact]
    public void Bad_segment_ids_dates_and_unknown_versions_are_reported()
    {
        var m = Hl7Message.Parse(TestData.AdtA01);
        m.AddSegment("zx1|1");
        m["MSH-7"] = "20261332";
        m["MSH-12"] = "9.9";
        var result = StructuralValidator.Instance.Validate(m);

        Assert.Contains(result.Issues, i => i.Code == "SEGMENT_ID" && i.Severity == ValidationSeverity.Error);
        Assert.Contains(result.Issues, i => i.Location == "MSH-7" && i.Code == "FORMAT");
        Assert.Contains(result.Issues, i => i.Location == "MSH-12" && i.Severity == ValidationSeverity.Warning);
    }

    [Theory]
    [InlineData("2026", true)]
    [InlineData("20261217", true)]
    [InlineData("202612171015", true)]
    [InlineData("20261217101530.1234+0100", true)]
    [InlineData("20260229", false)]
    [InlineData("20261217250000", false)]
    [InlineData("2026-12-17", false)]
    public void Hl7_dates_are_checked(string value, bool valid) => Assert.Equal(valid, Hl7DateTime.IsValid(value));

    [Fact]
    public void Rule_set_checks_segments_fields_and_values()
    {
        var rules = new Hl7RuleSet()
            .ForMessageType("ADT^A01")
                .RequireSegment("PV1")
                .RequireSegment("NK1")
                .RequireField("PID-3")
                .RequireField("PID-7")
                .AllowedValues("PID-8", "M", "U")
                .MaxLength("PID-5-1", 2)
                .Matches("PID-3-1", @"^\d+$", "must be digits")
                .IsDateTime("PID-7")
            .ForMessageType("ORU")
                .RequireSegment("OBR");

        var result = rules.Validate(Hl7Message.Parse(TestData.AdtA01));
        var codes = result.Issues.Select(i => $"{i.Location}:{i.Code}").ToList();

        Assert.Contains("NK1:SEGMENT_REQUIRED", codes);
        Assert.Contains("PID-8:VALUE_NOT_ALLOWED", codes);
        Assert.Contains("PID-5-1:MAX_LENGTH", codes);
        Assert.DoesNotContain(codes, c => c.StartsWith("PV1", StringComparison.Ordinal));
        Assert.DoesNotContain(codes, c => c.StartsWith("OBR", StringComparison.Ordinal)); // ORU rules do not apply
        Assert.DoesNotContain(codes, c => c.StartsWith("PID-3", StringComparison.Ordinal));
    }

    [Fact]
    public void Field_rules_check_every_segment_occurrence()
    {
        var rules = new Hl7RuleSet().ForAllMessages().RequireField("OBX-11");
        var result = rules.Validate(Hl7Message.Parse(TestData.AdtA01));

        Assert.Equal(["OBX[1]-11", "OBX[2]-11"], result.Issues.Select(i => i.Location));
    }

    [Fact]
    public void Message_code_only_groups_match_any_trigger()
    {
        var rules = new Hl7RuleSet { IncludeStructuralChecks = false }.ForMessageType("ADT").RequireSegment("ZZZ");
        Assert.False(rules.Validate(Hl7Message.Parse(TestData.Adt(1, "A08"))).IsValid);
    }

    [Fact]
    public void Segment_order_and_custom_rules()
    {
        var rules = new Hl7RuleSet()
            .ForAllMessages()
            .SegmentOrder("MSH", "PID", "PV1", "OBX")
            .Custom("PID", m => m["PID-5-1"].Length == 0 ? "Family name is missing." : null);

        var m = Hl7Message.Parse(TestData.AdtA01);
        Assert.True(rules.Validate(m).IsValid);

        m.InsertSegment(1, "PV1|1");
        m["PID-5-1"] = "";
        var result = rules.Validate(m);
        Assert.Contains(result.Issues, i => i.Code == "SEGMENT_ORDER");
        Assert.Contains(result.Issues, i => i.Code == "CUSTOM");
    }

    [Fact]
    public void Issue_descriptions_never_contain_field_values()
    {
        var m = Hl7Message.Parse(TestData.AdtA01);
        var rules = new Hl7RuleSet().ForAllMessages()
            .AllowedValues("PID-5-1", "X").MaxLength("PID-5-2", 1).Matches("PID-11-3", "^[0-9]+$");
        string report = rules.Validate(m).ToString();

        Assert.DoesNotContain("DOE", report);
        Assert.DoesNotContain("JANE", report);
        Assert.DoesNotContain("LEEDS", report);
    }

    [Fact]
    public void Bad_rule_paths_fail_when_rules_are_built() =>
        Assert.Throws<Hl7PathException>(() => new Hl7RuleSet().ForAllMessages().RequireField("PID5"));
}
