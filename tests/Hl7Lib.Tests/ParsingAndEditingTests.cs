namespace Hl7Lib.Tests;

public class ParsingTests
{
    [Fact]
    public void Parses_segments_and_header_fields()
    {
        var m = Hl7Message.Parse(TestData.AdtA01);

        Assert.Equal(6, m.Segments.Count);
        Assert.Equal("ADT^A01", m.MessageType);
        Assert.Equal("MSG00001", m.ControlId);
        Assert.Equal("2.5.1", m.Version);
    }

    [Fact]
    public void Msh_field_numbering_follows_the_standard()
    {
        var m = Hl7Message.Parse(TestData.AdtA01);

        Assert.Equal("|", m["MSH-1"]);
        Assert.Equal("^~\\&", m["MSH-2"]);
        Assert.Equal("SENDAPP", m["MSH-3"]);
        Assert.Equal("MSG00001", m["MSH-10"]);
    }

    [Fact]
    public void Unchanged_message_round_trips_exactly()
    {
        var m = Hl7Message.Parse(TestData.AdtA01);
        Assert.Equal(TestData.AdtA01, m.ToString());
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Accepts_other_line_endings_and_writes_carriage_returns(string ending)
    {
        var m = Hl7Message.Parse(TestData.AdtA01.Replace("\r", ending));
        Assert.Equal(TestData.AdtA01, m.ToString());
    }

    [Fact]
    public void Strips_mllp_framing_and_byte_order_mark()
    {
        var m = Hl7Message.Parse("\uFEFF\x0B" + TestData.AdtA01 + "\x1C\r");
        Assert.Equal(TestData.AdtA01, m.ToString());
    }

    [Fact]
    public void Reads_custom_delimiters_from_msh()
    {
        const string text = "MSH#$*@!#APP#FAC#####ADT$A01#1#P#2.5\rPID#1##123$$$H!X\r";
        var m = Hl7Message.Parse(text);

        Assert.Equal('#', m.Encoding.FieldSeparator);
        Assert.Equal("ADT$A01", m.MessageType);
        Assert.Equal("H", m.GetValue("PID-3-4-1"));
        Assert.Equal("X", m.GetValue("PID-3-4-2"));
        Assert.Equal(text, m.ToString());
    }

    [Fact]
    public void Reads_v27_truncation_character()
    {
        var m = Hl7Message.Parse("MSH|^~\\&#|A|B|C|D|20260101||ADT^A01|1|P|2.7\r");
        Assert.Equal('#', m.Encoding.TruncationCharacter);
        m.SetValue("MSH-3", "A#B");
        Assert.Contains("A\\P\\B", m.ToString());
        Assert.Equal("A#B", m["MSH-3"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("PID|1||123\r")]
    [InlineData("MSH|^~|A\r")]
    [InlineData("MSH|^^\\&|A\r")]
    public void Rejects_malformed_messages(string text)
    {
        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse(text));
        Assert.False(Hl7Message.TryParse(text, out _, out string? error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Single_parse_rejects_multiple_messages_but_ParseMany_splits_them()
    {
        string two = TestData.Adt(1) + TestData.Adt(2);
        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse(two));

        var many = Hl7Parser.ParseMany(two);
        Assert.Equal(["MSG00001", "MSG00002"], many.Select(m => m.ControlId));
    }

    [Fact]
    public void ParseMany_reads_batch_files()
    {
        string batch = "FHS|^~\\&|APP\rBHS|^~\\&|APP\r" + TestData.Adt(1) + TestData.Adt(2) + "BTS|2\rFTS|1\r";
        Assert.Equal(2, Hl7Parser.ParseMany(batch).Count);
        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse(batch));
    }
}

public class EditingTests
{
    private static Hl7Message Msg() => Hl7Message.Parse(TestData.AdtA01);

    [Fact]
    public void Gets_and_sets_components()
    {
        var m = Msg();
        Assert.Equal("DOE", m.GetValue("PID-5-1"));
        Assert.Equal("DOE", m.GetValue("PID.5.1"));

        m.SetValue("PID-5-1", "SMITH");
        Assert.Equal("SMITH", m["PID-5-1"]);
        Assert.Equal("JANE", m["PID-5-2"]);
        Assert.Contains("|SMITH^JANE^Q|", m.ToString());
    }

    [Fact]
    public void Whole_field_with_parts_is_returned_encoded()
    {
        var m = Msg();
        Assert.Equal("DOE^JANE^Q", m["PID-5"]);
        Assert.Equal("12345^^^HOSP^MR~67890^^^NHS^NH", m["PID-3"]);
    }

    [Fact]
    public void Escapes_delimiters_on_set_and_decodes_on_get()
    {
        var m = Msg();
        const string tricky = "A|B^C&D~E\\F";
        m.SetValue("PID-5-1", tricky);

        Assert.Contains("A\\F\\B\\S\\C\\T\\D\\R\\E\\E\\F", m.ToString());
        Assert.Equal(tricky, m["PID-5-1"]);

        var reparsed = Hl7Message.Parse(m.ToString());
        Assert.Equal(tricky, reparsed["PID-5-1"]);
    }

    [Fact]
    public void Line_breaks_in_values_are_escaped()
    {
        var m = Msg();
        m.SetValue("OBX-5", "line1\r\nline2");
        Assert.Equal(6, Hl7Message.Parse(m.ToString()).Segments.Count);
        Assert.Equal("line1\r\nline2", m["OBX-5"]);
    }

    [Fact]
    public void Keeps_unknown_escape_sequences_and_decodes_hex()
    {
        var m = Msg();
        m.SetRawValue("OBX-5", "a\\.br\\b\\X41\\");
        Assert.Equal("a\\.br\\bA", m["OBX-5"]);
    }

    [Fact]
    public void Repetitions_are_addressed_with_parentheses()
    {
        var m = Msg();
        Assert.Equal("67890", m["PID-3(2)-1"]);

        m.SetValue("PID-3(3)-1", "NEW");
        m.SetValue("PID-3(3)-4", "LOCAL");
        Assert.Equal("12345^^^HOSP^MR~67890^^^NHS^NH~NEW^^^LOCAL", m["PID-3"]);
    }

    [Fact]
    public void Segment_occurrences_are_addressed_with_brackets()
    {
        var m = Msg();
        Assert.Equal("5.4", m["OBX-5"]);
        Assert.Equal("135", m["OBX[2]-5"]);

        m["OBX[2]-5"] = "140";
        Assert.Equal("140", m.GetSegment("OBX", 2)!.GetValue(5));
        Assert.Equal(2, m.SetValueInAll("OBX-11", "F"));
    }

    [Fact]
    public void Setting_beyond_the_end_adds_fields_and_components()
    {
        var m = Msg();
        m.SetValue("PV1-19-1", "VISIT1");
        m.SetValue("PV1-19-4", "HOSP");
        Assert.EndsWith("PV1|1|I|WARD1^101^A||||||||||||||||VISIT1^^^HOSP\r", m.ToString().Split("OBX")[0]);
    }

    [Fact]
    public void Sub_components_can_be_read_and_set()
    {
        var m = Msg();
        m.SetValue("PID-3-4-1", "HOSP");
        m.SetValue("PID-3-4-2", "1.2.3");
        Assert.Equal("1.2.3", m["PID-3-4-2"]);
        Assert.Equal("HOSP&1.2.3", m["PID-3-4"]);
    }

    [Fact]
    public void SetRawValue_parses_structure()
    {
        var m = Msg();
        m.SetRawValue("PID-5", "SMITH^JOHN~ALIAS^J");
        Assert.Equal("JOHN", m["PID-5-2"]);
        Assert.Equal("ALIAS", m["PID-5(2)-1"]);
    }

    [Fact]
    public void Rejects_invalid_raw_values_and_paths()
    {
        var m = Msg();
        Assert.Throws<Hl7PathException>(() => m.SetRawValue("PID-5", "A|B"));
        Assert.Throws<Hl7PathException>(() => m.SetRawValue("PID-5-1", "A^B"));
        Assert.Throws<Hl7PathException>(() => m.SetValue("MSH-1", "#"));
        Assert.Throws<Hl7PathException>(() => m.SetValue("MSH-2", "x"));
        Assert.Throws<Hl7PathException>(() => m.GetValue("PID"));
        Assert.Throws<Hl7PathException>(() => m.GetValue("PID-0"));
    }

    [Fact]
    public void Missing_segments_read_as_empty_and_throw_on_set()
    {
        var m = Msg();
        Assert.Equal("", m["ZZZ-1"]);
        Assert.Equal("", m["PID-99-3"]);
        Assert.Throws<Hl7PathException>(() => m.SetValue("ZZZ-1", "x"));
    }

    [Fact]
    public void Adds_inserts_and_removes_segments()
    {
        var m = Msg();
        m.AddSegment("ZXX|1|Custom");
        m.InsertSegmentAfter("PID", "NTE|1||Note");
        Assert.Equal(["MSH", "EVN", "PID", "NTE", "PV1", "OBX", "OBX", "ZXX"], m.Segments.Select(s => s.Name));

        Assert.Equal(2, m.RemoveSegments("OBX"));
        Assert.False(m.HasSegment("OBX"));
        Assert.Throws<InvalidOperationException>(() => m.RemoveSegments("MSH"));
        Assert.Throws<InvalidOperationException>(() => m.AddSegment("MSH|^~\\&|X"));

        var nte = m.AddSegment("NTE");
        nte.SetValue(3, "a^b");
        Assert.EndsWith("NTE|||a\\S\\b\r", m.ToString());
    }

    [Fact]
    public void Create_builds_a_valid_message()
    {
        var m = Hl7Message.Create("ADT^A08", "CTRL1");
        m.AddSegment("PID").SetValue(5, "DOE", component: 1);

        var reparsed = Hl7Message.Parse(m.ToString());
        Assert.Equal("ADT^A08", reparsed.MessageType);
        Assert.Equal("CTRL1", reparsed.ControlId);
        Assert.Equal("DOE", reparsed["PID-5-1"]);
        Assert.True(Validation.StructuralValidator.Instance.Validate(reparsed).IsValid);
    }

    [Fact]
    public void Clone_is_independent()
    {
        var m = Msg();
        var copy = m.Clone();
        copy["PID-5-1"] = "OTHER";
        Assert.Equal("DOE", m["PID-5-1"]);
    }

    [Fact]
    public void TrimTrailingEmptyFields_removes_empty_tail()
    {
        var m = Msg();
        var pid = m.GetSegment("PID")!;
        pid.TrimTrailingEmptyFields();
        Assert.EndsWith("LS1 1AA", pid.ToString());
    }
}
