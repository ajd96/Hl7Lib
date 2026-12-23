using System.Text;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Sources;

namespace Hl7Lib.Tests;

/// <summary>Problems found by fuzz testing the parser in December 2026.</summary>
public class FuzzRegressionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ----- MLLP framing characters -------------------------------------------------------------------

    [Theory]
    [InlineData("Hello\u001C")]
    [InlineData("\u000BHello")]
    [InlineData("a\u001C\r\u000BMSH|")]
    public void Framing_characters_in_values_are_escaped_and_read_back(string value)
    {
        var m = Hl7Message.Parse(TestData.AdtA01 + "NTE|1||x\r");
        m["NTE-3"] = value;

        string text = m.ToString();

        Assert.DoesNotContain('\u001C', text);
        Assert.DoesNotContain('\u000B', text);
        Assert.Equal(value, m["NTE-3"]);
        Assert.Equal(value, Hl7Message.Parse(text)["NTE-3"]);
    }

    [Theory]
    [InlineData('\u000B')]
    [InlineData('\u001C')]
    public void Framing_characters_are_refused_in_raw_text_and_new_segments(char framing)
    {
        var m = Hl7Message.Parse(TestData.AdtA01);

        Assert.Throws<Hl7PathException>(() => m.SetRawValue("PID-5", $"DOE{framing}"));
        Assert.Throws<Hl7PathException>(() => m.GetSegment("PID")!.Field(5).Raw = $"DOE{framing}");
        Assert.Throws<Hl7ParseException>(() => m.AddSegment($"{framing}PI|1"));
        Assert.Throws<Hl7ParseException>(() => m.InsertSegmentAfter("PID", $"NTE|1||x{framing}"));
        Assert.Equal(TestData.AdtA01, m.ToString());
    }

    [Fact]
    public void A_received_framing_character_never_ends_up_before_the_segment_terminator()
    {
        const string text = "MSH|^~\\&|A|B|C|D|2026||ADT^A01|1|P|2.5.1\rPID|1||1||DOE\u001C||\r";
        var m = Hl7Message.Parse(text);
        Assert.Equal(text, m.ToString()); // untouched: byte for byte

        m.GetSegment("PID")!.TrimTrailingEmptyFields();

        Assert.EndsWith("DOE\\X1C\\\r", m.ToString());
        Assert.Equal(m.ToString(), m.Clone().ToString());
    }

    [Theory]
    [InlineData('\u001C')]
    [InlineData('\u0001')]
    [InlineData('\uD800')]
    public void Control_characters_and_half_characters_cannot_be_delimiters(char delimiter)
    {
        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse($"MSH{delimiter}^~\\&{delimiter}A{delimiter}B"));
        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse($"MSH|^~\\{delimiter}|A|B"));
    }

    // ----- Finding MSH-18 in a multi-byte header ------------------------------------------------------

    [Theory]
    [InlineData("GB 18030-2000")]
    [InlineData("BIG-5")]
    [InlineData("KS X 1001")]
    [InlineData("UNICODE UTF-8")]
    [InlineData("")]
    public void Every_character_of_the_character_set_can_be_used_in_the_header(string charset)
    {
        var encoding = Hl7Charset.FromName(charset)!;
        int tested = 0, withSeparatorByte = 0;
        for (int c = 0x4E00; c <= 0x9FA5; c++)
        {
            byte[] bytes;
            string text = $"MSH|^~\\&|LAB|{(char)c}|C|D|2026||ADT^A01|1|P|2.5.1||||||{charset}\r";
            try { bytes = encoding.GetBytes(text); }
            catch (EncoderFallbackException) { continue; }

            tested++;
            if (bytes.Count(b => b == '|') > text.Count(ch => ch == '|')) withSeparatorByte++;
            Assert.Equal(text, Hl7Charset.Decode(bytes));
        }
        Assert.True(tested > 4000);
        Assert.Equal(charset is "GB 18030-2000" or "BIG-5", withSeparatorByte > 50);
    }

    [Theory]
    [InlineData("")]
    [InlineData("UNICODE UTF-8")]
    [InlineData("8859/1")]
    public void A_non_ASCII_delimiter_is_read_in_the_declared_character_set(string charset)
    {
        string text = $"MSH§^~\\&§LAB§É§C§D§2026§§ADT^A01§1§P§2.5.1§§§§§§{charset}\r";

        Assert.Equal(text, Hl7Charset.Decode(Hl7Charset.Encode(text)));
    }

    // ----- One bad message in a file ------------------------------------------------------------------

    private static Task<Hl7ProcessingResult> Run(byte[] bytes, Encoding? encoding = null, Hl7ProcessingOptions? options = null) =>
        new Hl7Pipeline(options).RunAsync(Hl7Source.FromStream(new MemoryStream(bytes), "batch", encoding), cancellationToken: Ct);

    private static byte[] WithBadByte(string text, string marker)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        bytes[bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker))] = 0xE9;
        return bytes;
    }

    private static string Statuses(Hl7ProcessingResult r) =>
        string.Join(' ', r.Messages.Select(m => m.Succeeded ? m.Message!.ControlId : m.Status.ToString()));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_invalid_byte_fails_only_its_own_message(bool explicitEncoding)
    {
        byte[] bytes = WithBadByte(TestData.Adt(1) + TestData.Adt(2) + TestData.Adt(3) + TestData.Adt(4), "TEST2");

        var result = await Run(bytes, explicitEncoding ? Encoding.UTF8 : null);

        Assert.Equal("MSG00001 Invalid MSG00003 MSG00004", Statuses(result));
        Assert.Equal(["batch#1", "batch#2", "batch#3", "batch#4"], result.Messages.Select(m => m.SourceId));
        Assert.Contains("not valid utf-8", result.Messages[1].Error);
    }

    [Fact]
    public async Task An_invalid_byte_after_a_byte_order_mark_fails_only_its_own_message()
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. WithBadByte(TestData.Adt(1) + TestData.Adt(2), "TEST2")];

        Assert.Equal("MSG00001 Invalid", Statuses(await Run(bytes)));
    }

    [Fact]
    public async Task An_unsupported_character_set_fails_only_its_own_message()
    {
        const string other = "MSH|^~\\&|A|B|C|D|2026||ADT^A01|X|P|2.5.1||||||NO SUCH SET\rPID|1||1||MÜLLER\r";

        Assert.Equal("MSG00001 Invalid MSG00002", Statuses(await Run(Encoding.UTF8.GetBytes(TestData.Adt(1) + other + TestData.Adt(2)))));
    }

    [Fact]
    public async Task A_bad_batch_segment_is_reported_and_loses_no_messages()
    {
        string text = "FHS|^~\\&|A\rBHS|^~\\&|A\r" + TestData.Adt(1) + TestData.Adt(2) + "BTS|2|note\rFTS|1\r";

        Assert.Equal("MSG00001 MSG00002 Invalid", Statuses(await Run(WithBadByte(text, "note"))));
        Assert.Equal("MSG00001 Invalid", Statuses(await Run(WithBadByte(text, "TEST2"))));
    }

    [Fact]
    public async Task Stray_lines_outside_any_message_fail_on_their_own()
    {
        Assert.Equal("Invalid MSG00001 MSG00002", Statuses(await Run(Encoding.UTF8.GetBytes("stray\r" + TestData.Adt(1) + TestData.Adt(2)))));
        Assert.Equal("MSG00001 Invalid MSG00002", Statuses(await Run(Encoding.UTF8.GetBytes(TestData.Adt(1) + "BTS|1\rstray\rtext\r" + TestData.Adt(2)))));
        Assert.Throws<Hl7ParseException>(() => Hl7BatchSplitter.Split("stray\r" + TestData.Adt(1)));
    }

    [Fact]
    public async Task A_file_with_one_unreadable_message_quarantines_only_that_one()
    {
        using var dir = new TempDir();
        string file = Path.Combine(dir.Sub("in"), "day.hl7");
        await File.WriteAllBytesAsync(file, WithBadByte(TestData.Adt(1) + TestData.Adt(2) + TestData.Adt(3), "TEST2"), Ct);
        var options = new Hl7ProcessingOptions
        {
            Output = new() { Mode = OutputMode.FilePerMessage, Directory = dir.Sub("out") },
            Validation = new() { OnFailure = FailureAction.Quarantine, QuarantineDirectory = dir.Sub("bad") },
        };

        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromFile(file), Ct);

        Assert.Equal("MSG00001 Quarantined MSG00003", Statuses(result));
        Assert.Equal(["MSG00001.hl7", "MSG00003.hl7"], dir.Files("out").Select(Path.GetFileName));
        Assert.Equal(["day_2.errors.txt"], dir.Files("bad").Select(Path.GetFileName));
    }

    [Fact]
    public async Task Text_in_two_byte_units_cannot_be_split_and_fails_whole()
    {
        byte[] bytes = [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(TestData.Adt(1)), 0x00, 0xD8, .. Encoding.Unicode.GetBytes(TestData.Adt(2))];

        Assert.Equal("Invalid", Statuses(await Run(bytes)));
    }

    [Fact]
    public async Task ISO_2022_text_is_still_refused_when_a_file_is_read_message_by_message()
    {
        string japanese = TestData.Adt(2).Replace("TEST2", "\u001B$B;3ED\u001B(B", StringComparison.Ordinal);

        Assert.Equal("MSG00001 Invalid MSG00003", Statuses(await Run(Encoding.ASCII.GetBytes(TestData.Adt(1) + japanese + TestData.Adt(3)))));
    }

    [Fact]
    public async Task An_ESC_character_in_a_value_can_be_written_and_read_back()
    {
        using var dir = new TempDir();
        var m = Hl7Message.Parse(TestData.Adt(1));
        m["PID-5-1"] = "A\u001B(B";

        string file = (await Hl7FileWriter.WriteAsync(m, Path.Combine(dir.Path, "a.hl7"), cancellationToken: Ct))!;

        var back = Assert.Single(await Hl7FileReader.ReadAsync(file, cancellationToken: Ct));
        Assert.Equal(m.ToString(), back.ToString());
        Assert.Equal("A\\X1B\\(B", back["PID-5-1"]);
    }

    [Fact]
    public async Task A_message_that_could_not_be_read_back_is_not_written()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "a.hl7");
        var m = Hl7Message.Parse(TestData.Adt(1).Replace("TEST1", "\u001B$B;3ED\u001B(B", StringComparison.Ordinal));

        await Assert.ThrowsAsync<Hl7Exception>(() => Hl7FileWriter.WriteAsync(m, path, cancellationToken: Ct));
        Assert.Empty(Directory.GetFiles(dir.Path));

        // Choosing the encoding still writes it.
        await Hl7FileWriter.WriteAsync(m, path, new Hl7FileWriteOptions { TextEncoding = Encoding.ASCII }, Ct);
        Assert.Contains("\u001B$B;3ED", await File.ReadAllTextAsync(path, Ct));
    }

    // ----- Anonymiser time ----------------------------------------------------------------------------

    private static Hl7Message WithIds(IEnumerable<string> ids) => Hl7Message.Parse(TestData.Adt(1).Replace("10001^^^HOSP^MR", string.Join('~', ids), StringComparison.Ordinal));

    [Fact]
    public void The_anonymiser_limits_the_different_identifiers_in_a_message()
    {
        var anonymizer = new Anonymization.Hl7Anonymizer();

        Assert.Throws<Hl7Exception>(() => anonymizer.Anonymize(WithIds(Enumerable.Range(0, 30_000).Select(i => $"{i}")), Ct));

        // Repeats cost nothing, and all get the same pseudonym.
        var repeated = WithIds(Enumerable.Repeat("12345", 30_000));
        anonymizer.Anonymize(repeated, Ct);
        string pseudonym = Assert.Single(repeated.GetRawValue("PID-3").Split('~').Distinct());
        Assert.NotEqual("12345", pseudonym);
    }

    [Fact]
    public void Anonymised_values_that_contain_a_delimiter_are_escaped()
    {
        // '@' separates fields and '.' components, so emails, decimals and fractions of a second need escaping.
        string text = "MSH@.~\\&@A@B@C@D@20260101@@ADT.A01@1@P@2\rPID@1@@1@@@@20260101101500\\S\\12@@@@@@joe\\F\\home\rOBX@1@NM@X@@1\\S\\5\r";
        var m = Hl7Message.Parse(text);

        new Anonymization.Hl7Anonymizer().Anonymize(m, Ct);

        Assert.EndsWith("@example.invalid", m["PID-13-1"]);
        Assert.Equal("1.5", m["OBX-5"]);
        Assert.EndsWith("101500.12", m["PID-7"]);
        Assert.Equal(m.ToString(), m.Clone().ToString());
    }

    [Fact]
    public void Many_patients_without_identifiers_are_anonymised_quickly()
    {
        var m = Hl7Message.Parse(TestData.Adt(1) + string.Concat(Enumerable.Repeat("PID|1\r", 30_000)));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        new Anonymization.Hl7Anonymizer().Anonymize(m, Ct);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"Took {clock.Elapsed}."); // it took minutes when each one hashed the whole message
    }

    [Theory]
    [InlineData("MR", "MR")]
    [InlineData("Dr.", "Dr.")]
    [InlineData("MR\u000B", "MR")]
    [InlineData("MR\u001C", "")]
    [InlineData("SMITH\u000B", "")]
    public void A_title_next_to_a_framing_character_does_not_stop_the_anonymiser(string title, string expected)
    {
        // Followed by another field, as framing characters at the end of a segment are dropped when it is read.
        var m = Hl7Message.Parse(TestData.Adt(1) + $"PID|1||1||DOE^JANE^^^{title}||19800101\rPV1|1|I|||||1^DOE^JANE^^^{title}|X\r");

        new Anonymization.Hl7Anonymizer().Anonymize(m, Ct);

        Assert.Equal(expected, m.Segments[^2].GetValue(5, 5));
        Assert.Equal(expected, m.Segments[^1].GetValue(7, 6));
    }

    [Fact]
    public void Anonymising_can_be_cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

#pragma warning disable xUnit1051 // this test needs its own token
        Assert.Throws<OperationCanceledException>(() => new Anonymization.Hl7Anonymizer().Anonymize(Hl7Message.Parse(TestData.AdtA01), cts.Token));
#pragma warning restore xUnit1051
    }

    // ----- Smaller points -----------------------------------------------------------------------------

    [Fact]
    public void A_sub_component_without_a_component_is_refused()
    {
        var pid = Hl7Message.Parse(TestData.AdtA01).GetSegment("PID")!;

        Assert.Throws<ArgumentException>(() => pid.SetValue(5, "X", subComponent: 2));
        Assert.Throws<ArgumentException>(() => pid.GetValue(5, subComponent: 2));
        Assert.Equal("DOE^JANE^Q", pid.GetValue(5));
    }

    [Theory]
    [InlineData("a\\X 9\\b")]
    [InlineData("a\\X9 \\b")]
    public void Hex_escapes_with_spaces_are_left_alone(string value) =>
        Assert.Equal(value, Hl7Encoding.Default.Unescape(value));

    [Fact]
    public void A_message_cannot_grow_past_what_the_parser_accepts()
    {
        var m = Hl7Message.Parse(TestData.Adt(1));
        while (m.Segments.Count < Hl7Path.MaxIndex) m.AddSegment("NTE");

        Assert.Throws<InvalidOperationException>(() => m.AddSegment("NTE"));
        Assert.Equal(Hl7Path.MaxIndex, m.Clone().Segments.Count);
    }

    [Fact]
    public void Messages_over_the_delimiter_limit_are_refused()
    {
        string header = TestData.Adt(1);

        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse(header + "NTE|1||" + new string('~', Hl7Parser.MaxDelimiters)));
        Assert.Equal(1_000_000, Hl7Parser.MaxDelimiters);
    }
}
