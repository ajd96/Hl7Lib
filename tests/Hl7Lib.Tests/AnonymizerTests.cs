using Hl7Lib.Anonymization;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Sources;

namespace Hl7Lib.Tests;

public sealed class AnonymizerTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private const string Full =
        "MSH|^~\\&|SENDAPP|SENDFAC|RECVAPP|RECVFAC|20261217101500||ORU^R01|MSG00001|P|2.5.1\r" +
        "PID|1||12345^^^HOSP^MR~9434765919^^^NHS^NH||DOE^JANE^Quinn^^MRS||19800101|F|||1 MAIN ST^Flat 2^LEEDS^^LS1 1AA^GBR^H||0113 496 0000^PRN^PH~^NET^Internet^jane.doe@mail.test\r" +
        "NK1|1|DOE^JOHN|SPO^Spouse|1 MAIN ST^^LEEDS^^LS1 1AA|07700 900123\r" +
        "PV1|1|I|WARD1^101^A||||C123^SMITH^ALAN^^^DR||||||||||||V998877\r" +
        "OBR|1|ORD1|FIL1|CBC^Full blood count|||20261216080000\r" +
        "OBX|1|NM|HGB^Haemoglobin||135|g/L|||||F|||20261216090000\r" +
        "OBX|2|TX|COMMENT^Comment||Jane Doe says she feels fine||||||F\r" +
        "OBX|3|ED|PDF^Report||^application^pdf^Base64^SmFuZSBEb2U=||||||F\r" +
        "NTE|1||Call Jane on 07700 900123\r" +
        "ZPI|1|Jane's secret local data\r";

    private static string[] Phi =>
    [
        "DOE", "JANE", "Quinn", "12345", "9434765919", "19800101", "MAIN ST", "Flat 2", "1AA", "0113 496 0000",
        "jane.doe", "JOHN", "07700 900123", "SMITH", "ALAN", "C123", "V998877", "feels fine", "SmFuZSBEb2U", "ZPI",
    ];

    [Fact]
    public void Removes_every_known_identifier()
    {
        string output = new Hl7Anonymizer(new() { Key = Key }).Anonymize(Full);

        foreach (string phi in Phi)
            Assert.DoesNotContain(phi, output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Keeps_structure_codes_and_results()
    {
        var m = Hl7Message.Parse(new Hl7Anonymizer(new() { Key = Key }).Anonymize(Full));

        Assert.Equal("ORU^R01", m.MessageType);
        Assert.Equal("MSG00001", m.ControlId);
        Assert.Equal(["MSH", "PID", "NK1", "PV1", "OBR", "OBX", "OBX", "OBX", "NTE"], m.Segments.Select(s => s.Name));
        Assert.Equal("135", m["OBX-5"]);
        Assert.Equal("HGB", m["OBX-3.1"]);
        Assert.Equal("F", m["PID-8"]);
        Assert.Equal("HOSP", m["PID-3.4"]);
        Assert.Equal("MR", m["PID-3.5"]);
        Assert.Equal("NHS", m["PID-3(2).4"]);
        Assert.Equal("MRS", m["PID-5.5"]);
        Assert.Equal("LEEDS", m["PID-11.3"]);
        Assert.Equal("LS1", m["PID-11.5"]);
        Assert.Equal("GBR", m["PID-11.6"]);
        Assert.Equal("PRN", m["PID-13.2"]);
        Assert.Equal("DR", m["PV1-7.6"]);
        Assert.Equal(Hl7Anonymizer.RedactedText, m["OBX[2]-5"]);
        Assert.Equal(string.Empty, m["OBX[3]-5"]);
        Assert.Equal(Hl7Anonymizer.RedactedText, m["NTE-3"]);
        Assert.EndsWith("@example.invalid", m["PID-13(2).4"]);
    }

    [Fact]
    public void Identifiers_keep_their_shape()
    {
        var m = Hl7Message.Parse(new Hl7Anonymizer(new() { Key = Key }).Anonymize(Full));

        Assert.Matches("^[0-9]{5}$", m["PID-3.1"]);
        Assert.Matches("^[0-9]{10}$", m["PID-3(2).1"]);
        Assert.Matches("^[A-Z][0-9]{3}$", m["PV1-7.1"]);
        Assert.Matches("^[0-9]{4} [0-9]{3} [0-9]{4}$", m["PID-13.1"]);
    }

    [Fact]
    public void Same_key_gives_the_same_pseudonyms_so_records_stay_linked()
    {
        string a = TestData.Adt(1);
        var first = Hl7Message.Parse(new Hl7Anonymizer(new() { Key = Key }).Anonymize(a));
        var second = Hl7Message.Parse(new Hl7Anonymizer(new() { Key = Key }).Anonymize(a));
        var otherKey = Hl7Message.Parse(new Hl7Anonymizer(new() { Key = Hl7Anonymizer.CreateKey() }).Anonymize(a));

        Assert.Equal(first.ToString(), second.ToString());
        Assert.NotEqual(first["PID-3.1"], otherKey["PID-3.1"]);

        // The same MRN in a merge segment maps to the same pseudonym as in PID-3.
        var merge = Hl7Message.Parse(new Hl7Anonymizer(new() { Key = Key }).Anonymize(
            "MSH|^~\\&|A|B|C|D|20261217||ADT^A40|1|P|2.5.1\rPID|1||10001^^^HOSP^MR\rMRG|10001^^^HOSP^MR\r"));
        Assert.Equal(merge["PID-3.1"], merge["MRG-1.1"]);
        Assert.Equal(first["PID-3.1"], merge["PID-3.1"]);
    }

    [Fact]
    public void Dates_move_by_the_same_amount_and_keep_precision()
    {
        var anonymizer = new Hl7Anonymizer(new() { Key = Key });
        var m = Hl7Message.Parse(anonymizer.Anonymize(Full));

        int shift = anonymizer.DateShiftDays;
        Assert.InRange(Math.Abs(shift), 1, 365);
        Assert.Equal(new DateOnly(1980, 1, 1).AddDays(shift).ToString("yyyyMMdd"), m["PID-7"]);
        Assert.Equal(new DateOnly(2026, 12, 17).AddDays(shift).ToString("yyyyMMdd") + "101500", m["MSH-7"]);
        Assert.EndsWith("090000", m["OBX-14"]);
    }

    [Fact]
    public void Explicit_date_shift_and_partial_dates()
    {
        var anonymizer = new Hl7Anonymizer(new() { Key = Key, DateShiftDays = -30 });
        var m = Hl7Message.Parse(anonymizer.Anonymize(
            "MSH|^~\\&|A|B|C|D|202612||ADT^A01|1|P|2.5.1\rPID|1||1||X^Y||2026+0100|F" + new string('|', 21) + "nonsense\r"));

        Assert.Equal("202611", m["MSH-7"]);
        Assert.Equal("2025+0100", m["PID-7"]);
        Assert.Equal(string.Empty, m["PID-29"]); // not a date: removed rather than kept
    }

    [Fact]
    public void Rules_can_be_overridden_and_extended()
    {
        var options = new Hl7AnonymizerOptions { Key = Key, RemoveZSegments = false };
        options.Rules.Add(new AnonymizeRule("PID", 7, AnonymizeAction.Keep));
        options.Rules.Add(new AnonymizeRule("ZPI", 2, AnonymizeAction.Redact));
        var m = Hl7Message.Parse(new Hl7Anonymizer(options).Anonymize(Full));

        Assert.Equal("19800101", m["PID-7"]);
        Assert.Equal(Hl7Anonymizer.RedactedText, m["ZPI-2"]);
    }

    [Fact]
    public void Escaped_delimiters_in_values_stay_valid()
    {
        var m = Hl7Message.Parse(new Hl7Anonymizer(new() { Key = Key }).Anonymize(
            "MSH|^~\\&|A|B|C|D|20261217||ADT^A01|1|P|2.5.1\rPID|1||A\\T\\B||O\\S\\BRIEN^SEAN\r"));

        Assert.Matches("^[A-Z]&[A-Z]$", m["PID-3.1"]);
        Assert.DoesNotContain("BRIEN", m.ToString());
        Assert.Equal(2, m.GetSegment("PID")!.Field(5).Repetition(1).Components.Count);
    }

    [Fact]
    public void Rejects_short_keys()
    {
        Assert.Throws<ArgumentException>(() => new Hl7Anonymizer(new() { Key = new byte[16] }));
    }

    [Fact]
    public async Task Works_as_a_parallel_pipeline_modification()
    {
        var anonymizer = new Hl7Anonymizer(new() { Key = Key });
        var result = await new Hl7Pipeline(new() { MaxDegreeOfParallelism = 8, Output = new() { Mode = OutputMode.None } })
            .RunAsync(Hl7Source.FromStrings(Enumerable.Range(1, 200).Select(i => TestData.Adt(i))), anonymizer.Anonymize,
                TestContext.Current.CancellationToken);

        Assert.Equal(200, result.SucceededCount);
        var sequential = new Hl7Anonymizer(new() { Key = Key });
        for (int i = 0; i < 200; i++)
        {
            Assert.DoesNotContain($"TEST{i + 1}", result.Messages[i].Message!.ToString());
            Assert.Equal(sequential.Anonymize(TestData.Adt(i + 1)), result.Messages[i].Message!.ToString());
        }
    }
}
