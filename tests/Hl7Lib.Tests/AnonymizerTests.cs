using System.Globalization;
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
        "LEEDS", "MSG00001", "Full blood count",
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
        Assert.Matches("^[A-Z]{3}[0-9]{5}$", m.ControlId);
        Assert.Equal("CBC", m["OBR-4.1"]);
        Assert.Equal(["MSH", "PID", "NK1", "PV1", "OBR", "OBX", "OBX", "OBX", "NTE"], m.Segments.Select(s => s.Name));
        Assert.Equal("135", m["OBX-5"]);
        Assert.Equal("HGB", m["OBX-3.1"]);
        Assert.Equal("F", m["PID-8"]);
        Assert.Equal("HOSP", m["PID-3.4"]);
        Assert.Equal("MR", m["PID-3.5"]);
        Assert.Equal("NHS", m["PID-3(2).4"]);
        Assert.Equal("MRS", m["PID-5.5"]);
        Assert.NotEmpty(m["PID-11.3"]);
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
    public void Clinical_dates_move_by_the_same_amount_and_keep_precision()
    {
        var anonymizer = new Hl7Anonymizer(new() { Key = Key });
        var m = Hl7Message.Parse(anonymizer.Anonymize(Full));

        int shift = anonymizer.GetDateShiftDays("12345");
        Assert.InRange(Math.Abs(shift), 1, 365);
        Assert.Equal(new DateOnly(2026, 12, 16).AddDays(shift).ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "080000", m["OBR-7"]);
        Assert.Equal(new DateOnly(2026, 12, 16).AddDays(shift).ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "090000", m["OBX-14"]);
        Assert.EndsWith("101500", m["MSH-7"]);
    }

    private static int DaysMoved(string real, string output) =>
        DateOnly.ParseExact(output[..8], "yyyyMMdd", CultureInfo.InvariantCulture).DayNumber - DateOnly.ParseExact(real, "yyyyMMdd", CultureInfo.InvariantCulture).DayNumber;

    [Fact]
    public void Knowing_when_a_message_was_sent_does_not_reveal_other_dates()
    {
        var anonymizer = new Hl7Anonymizer(new() { Key = Key });
        int sentGivesClinical = 0, clinicalGivesBirth = 0;
        for (int i = 0; i < 200; i++)
        {
            var m = Hl7Message.Parse(anonymizer.Anonymize(
                $"MSH|^~\\&|A|B|C|D|20261221||ADT^A01|1|P|2.5.1\rEVN||20261221\rPID|1||P{i}||||19800515\rNK1|1|||||||||||||||19800515\rPV1|1|I" + new string('|', 42) + "20261221\r"));
            int sent = DaysMoved("20261221", m["MSH-7"]), clinical = DaysMoved("20261221", m["PV1-44"]), birth = DaysMoved("19800515", m["PID-7"]);

            Assert.Equal(sent, DaysMoved("20261221", m["EVN-2"]));
            Assert.Equal(anonymizer.GetDateShiftDays($"P{i}"), clinical);
            Assert.InRange(clinical - birth, 1, 365); // never born after their own admission; at most a year older
            Assert.Equal(m["PID-7"], m["NK1-16"]);
            if (sent == clinical) sentGivesClinical++;
            if (sent == birth || clinical == birth) clinicalGivesBirth++;
        }
        Assert.InRange(sentGivesClinical, 0, 5);  // only by chance (1 in 730)
        Assert.InRange(clinicalGivesBirth, 0, 5);
    }

    [Fact]
    public void The_order_of_a_patients_identifiers_does_not_change_their_dates()
    {
        var anonymizer = new Hl7Anonymizer(new() { Key = Key });
        string Dates(string ids)
        {
            var m = Hl7Message.Parse(anonymizer.Anonymize($"MSH|^~\\&|A|B|C|D|20261221||ADT^A01|1|P|2.5.1\rPID|1||{ids}||||19800515||||||||||||||||||||||20261220\r"));
            return m["MSH-7"] + m["PID-7"] + m["PID-29"];
        }

        Assert.Equal(Dates("123^^^H^MR~943^^^N^NH"), Dates("943^^^N^NH~123^^^H^MR"));
        Assert.Equal(Dates("123^^^H^MR"), Dates("\"\"~ 123 ^^^H^MR"));
        Assert.NotEqual(Dates("123"), Dates("124"));
    }

    [Theory]
    [InlineData("OBX|1|CWE|A||19800515", "19800515")]
    [InlineData("OBX|1|ID|A||9434765919", "9434765919")]
    [InlineData("OBX|1|NM|A|19800515|5", "19800515")]
    [InlineData("OBX|1|NM|A|1980-05-15|5", "1980-05-15")]
    [InlineData("OBX|1|CWE|A||DOB19800515", "19800515")]
    [InlineData("OBX|1|CWE|A||9434765919^^SCT", "9434765919")] // called SNOMED CT, but not a valid SNOMED CT code
    [InlineData("OBX|1|CWE|A||X&19800515", "19800515")]
    [InlineData("PID|9434765919||1", "9434765919")]
    [InlineData("PID|1||1||||||||||^5551234567", "5551234567")]
    [InlineData("NK1|1||SPO|||^555-123-4567", "555-123-4567")]
    [InlineData("PV1|1|I|W^^^19800515", "19800515")]
    public void Dates_and_patient_numbers_in_code_fields_are_removed(string segment, string secret)
    {
        string output = new Hl7Anonymizer(new() { Key = Key }).Anonymize("MSH|^~\\&|A|B|C|D|2026||ORU^R01|1|P|2.5.1\r" + segment + "\r");
        Assert.DoesNotContain(secret, output);
    }

    [Theory]
    [InlineData("73211009^^SCT")]                              // diabetes mellitus
    [InlineData("1234^^L^22298006^^SNOMED-CT")]                // heart attack, as the alternate code
    [InlineData("39720311000001101^^dm+d")]                    // long format, UK drug extension
    [InlineData("0777-3105-02^^NDC")]
    [InlineData("21112-8^^LN")]
    [InlineData("I10^^2.16.840.1.113883.6.90")]
    [InlineData("A1^^550e8400-e29b-41d4-a716-446655440000")]
    public void Real_codes_and_coding_systems_are_kept(string code)
    {
        var m = Hl7Message.Parse(new Hl7Anonymizer(new() { Key = Key }).Anonymize($"MSH|^~\\&|A|B|C|D|2026||ORU^R01|1|P|2.5.1\rOBX|1|CWE|{code}||{code}\r"));
        Assert.Equal([code, code], [m["OBX-3"], m["OBX-5"]]);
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
        var options = new Hl7AnonymizerOptions { Key = Key };
        options.Rules.Add(new AnonymizeRule("PID", 7, AnonymizeAction.Keep));
        options.Rules.Add(new AnonymizeRule("ZPI", 2, AnonymizeAction.Redact));
        var m = Hl7Message.Parse(new Hl7Anonymizer(options).Anonymize(Full));

        Assert.Equal("19800101", m["PID-7"]);
        Assert.Equal(Hl7Anonymizer.RedactedText, m["ZPI-2"]);
        Assert.Equal(string.Empty, m["ZPI-1"]); // only the listed field is kept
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

    /// <summary>Each case puts the word SECRETNAME (or a real-looking number) somewhere a sender might.</summary>
    [Theory]
    [InlineData("PID|1||1^SECRETNAME^SECRETNAME^HOSP^MR^SECRET NAME^20200101")]
    [InlineData("PID|1||1||A^B^SECRETNAME^SECRETNAME^SECRETNAME^SECRETNAME^L^SECRETNAME")]
    [InlineData("PID|1||1||A^B|||F SECRETNAME")]
    [InlineData("PID|1||1||||SECRETNAME")]
    [InlineData("PID|1||1||||19800101 SECRETNAME")]
    [InlineData("PID|1||1||||||SECRETNAME")]
    [InlineData("PID|1||1||||||||1 HIGH ST^SECRETNAME^SECRETNAME^SECRETNAME^SECRETNAME^SECRETNAME^SECRETNAME^SECRETNAME")]
    [InlineData("PID|1||1||||||||||0113 496 0000 ask for SECRETNAME^^^SECRETNAME^^^^^SECRETNAME")]
    [InlineData("PID|1||1||||||||||||||||||||SECRETNAME")]
    [InlineData("PID|1||1||||||||||||||||||||||||||||||||||||||SECRETNAME")]
    [InlineData("NK1|1|A^B|SPO^SECRETNAME^^^SECRETNAME^^^^SECRETNAME")]
    [InlineData("PV1|1|I|WARD^1^2|||||||||||||||||||||||||||||||||||||||||SECRETNAME")]
    [InlineData("OBR|1|2|3|CBC^SECRETNAME|||||||||SECRETNAME")]
    [InlineData("OBR|1|2|3|CBC|||||||||||||||||||||||||||SECRETNAME")]
    [InlineData("OBX|1|NM|A||SECRETNAME")]
    [InlineData("OBX|1|CWE|A||X1^SECRETNAME^L^^^^^^SECRETNAME")]
    [InlineData("OBX|1|XPN|A||SECRETNAME^SECRETNAME")]
    [InlineData("OBX|1|XAD|A||SECRETNAME^SECRETNAME^SECRETNAME")]
    [InlineData("OBX|1|ST|A||SECRETNAME")]
    [InlineData("OBX|1||A||SECRETNAME")]
    [InlineData("OBX|1|QQ|A||SECRETNAME^SECRETNAME")]
    [InlineData("DG1|1||I10^SECRETNAME|SECRETNAME")]
    [InlineData("AL1|1||PEN^SECRETNAME||SECRETNAME")]
    [InlineData("IN1|1|PLAN|CO|SECRETNAME^X|SECRETNAME")]
    [InlineData("IN2|SECRETNAME|SECRETNAME")]
    [InlineData("ACC|20200101|SECRETNAME")]
    [InlineData("ADD|SECRETNAME")]
    [InlineData("zpi|SECRETNAME")]
    [InlineData("ZZZ|SECRETNAME")]
    [InlineData("pid|1||SECRETNAME||SECRETNAME^SECRETNAME")]
    public void Personal_data_in_unexpected_places_is_removed(string segment)
    {
        string output = new Hl7Anonymizer(new() { Key = Key }).Anonymize(
            "MSH|^~\\&|A|B|C|D|20261217|SECRETNAME|ORU^R01|1|P|2.5.1\r" + segment + "\r");

        Assert.DoesNotContain("SECRETNAME", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET NAME", output, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("9434765919")]  // an NHS number sent as a numeric result
    [InlineData("07700900123")]
    [InlineData("19800101")]
    public void Long_numbers_in_numeric_results_are_removed(string value)
    {
        string output = new Hl7Anonymizer(new() { Key = Key }).Anonymize($"MSH|^~\\&|A|B|C|D|2026||ORU^R01|1|P|2.5.1\rOBX|1|NM|A||{value}\r");
        Assert.DoesNotContain(value, output);
    }

    [Theory]
    [InlineData("5.4")]
    [InlineData("-3")]
    [InlineData("1000000")]
    [InlineData("120.55")]
    public void Ordinary_numeric_results_are_kept(string value)
    {
        var m = Hl7Message.Parse(new Hl7Anonymizer(new() { Key = Key }).Anonymize($"MSH|^~\\&|A|B|C|D|2026||ORU^R01|1|P|2.5.1\rOBX|1|NM|A||{value}|mmol/L\r"));
        Assert.Equal(value, m["OBX-5"]);
        Assert.Equal("mmol/L", m["OBX-6"]);
    }

    [Theory]
    [InlineData("SW1A1AA", "SW1A")]
    [InlineData("LS1 1AA", "LS1")]
    [InlineData("90210-1234", "902")]
    [InlineData("75008 PARIS", "")]
    public void Postcodes_are_cut_to_their_area(string postcode, string expected)
    {
        var m = Hl7Message.Parse(new Hl7Anonymizer(new() { Key = Key }).Anonymize($"MSH|^~\\&|A|B|C|D|2026||ADT^A01|1|P|2.5.1\rPID|1||1||||||||A^^B^^{postcode}^GBR\r"));
        Assert.Equal(expected, m["PID-11.5"]);
    }

    [Fact]
    public void Each_patient_has_their_own_date_shift()
    {
        var anonymizer = new Hl7Anonymizer(new() { Key = Key });
        var shifts = Enumerable.Range(1, 200).Select(i => anonymizer.GetDateShiftDays($"P{i}")).ToList();

        Assert.All(shifts, s => Assert.InRange(Math.Abs(s), 1, 365));
        Assert.True(shifts.Distinct().Count() > 100);

        // Two patients in one message: each one's dates move by their own offset.
        var m = Hl7Message.Parse(anonymizer.Anonymize(
            "MSH|^~\\&|A|B|C|D|2026||ORU^R01|1|P|2.5.1\rPID|1||P1||||19800101\rOBX|1|DT|A||20260101\rPID|2||P2||||19800101\rOBX|1|DT|A||20260101\r"));
        string Moved(int year, string id) => new DateOnly(year, 1, 1).AddDays(anonymizer.GetDateShiftDays(id)).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        Assert.NotEqual(m["PID[1]-7"], m["PID[2]-7"]);
        Assert.Equal([Moved(2026, "P1"), Moved(2026, "P2")], [m["OBX[1]-5"], m["OBX[2]-5"]]);
    }

    [Theory]
    [InlineData("D4", 10_000)]
    [InlineData("D3", 1_000)]
    public void Pseudonyms_never_collide(string format, int count)
    {
        // Every value of the shape is used, so a single collision would show.
        using var hash = new KeyedHash(Key);
        var output = Enumerable.Range(0, count).Select(i => ShapePermutation.Map(hash, "id", i.ToString(format))).ToHashSet();
        Assert.Equal(count, output.Count);
        Assert.All(output, o => Assert.Matches("^[0-9]+$", o));
    }

    [Fact]
    public void Pseudonyms_replace_non_ascii_and_very_long_identifiers()
    {
        using var hash = new KeyedHash(Key);
        Assert.Matches("^X[0-9A-F]{24}$", ShapePermutation.Map(hash, "id", "\u0661\u0662\u0663"));
        Assert.Matches("^X[0-9A-F]{24}$", ShapePermutation.Map(hash, "id", new string('7', 65)));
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
