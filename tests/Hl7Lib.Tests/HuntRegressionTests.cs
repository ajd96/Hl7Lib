using System.Diagnostics;
using System.Globalization;
using System.Text;
using Hl7Lib.Anonymization;
using Hl7Lib.Audit;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Retention;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;
using Hl7Lib.Validation;

namespace Hl7Lib.Tests;

/// <summary>One or more tests for each problem found in the manual search of December 2026.</summary>
public sealed class HuntRegressionTests : IDisposable
{
    private const string Msh = "MSH|^~\\&|A|B|C|D|20260101120000||ADT^A01|M1|P|2.5.1\r";
    private const string Pid = "PID|1||12345||FICTIONAL^PAT\r";

    private readonly TempDir _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private string Write(string folder, string name, string text = Msh)
    {
        string path = Path.Combine(_dir.Sub(folder), name);
        File.WriteAllText(path, text);
        return path;
    }

    private static Task<Hl7ProcessingResult> Run(IHl7Source source, Action<Hl7ProcessingOptions>? configure = null, Action<Hl7Message>? modify = null)
    {
        var options = new Hl7ProcessingOptions();
        configure?.Invoke(options);
        var pipeline = new Hl7Pipeline(options);
        return modify is null ? pipeline.RunAsync(source, Ct) : pipeline.RunAsync(source, modify, Ct);
    }

    // ----- Files never replace each other -----

    [Theory]
    [InlineData("^^")]
    [InlineData("~")]
    [InlineData("&")]
    public void Reading_a_field_does_not_change_whether_it_is_empty(string raw)
    {
        var untouched = Hl7Message.Parse($"{Msh}NTE|1||{raw}\r").Segments[1];
        var read = Hl7Message.Parse($"{Msh}NTE|1||{raw}\r").Segments[1];
        Assert.NotEmpty(read.Field(3).Repetitions);
        Assert.True(untouched.Field(3).IsEmpty);
        untouched.TrimTrailingEmptyFields();
        read.TrimTrailingEmptyFields();
        Assert.Equal("NTE|1", untouched.ToString());
        Assert.Equal("NTE|1", read.ToString());
    }

    [Theory]
    [InlineData(OverwritePolicy.Rename)]
    [InlineData(OverwritePolicy.Fail)]
    [InlineData(OverwritePolicy.Skip)]
    public async Task Writers_using_the_same_names_at_once_never_replace_each_others_files(OverwritePolicy policy)
    {
        string folder = _dir.Sub("out");
        const int writers = 8, names = 150;
        var reported = new System.Collections.Concurrent.ConcurrentBag<(string Path, string Text)>();
        using var together = new Barrier(writers);
        var threads = Enumerable.Range(0, writers).Select(w => new Thread(() =>
        {
            for (int n = 0; n < names; n++)
            {
                string text = $"{w}:{n}", target = Path.Combine(folder, $"M{n}.hl7"), temp = SafeFile.TempPathFor(target);
                File.WriteAllText(temp, text);
                together.SignalAndWait();
                try
                {
                    if (SafeFile.CommitTemp(temp, target, policy) is { } path) reported.Add((path, text));
                }
                catch (IOException) when (policy == OverwritePolicy.Fail)
                {
                    // Another writer was first.
                }
                SafeFile.TryDelete(temp);
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        await Task.Run(() => threads.ForEach(t => t.Join()), Ct);

        Assert.Equal(policy == OverwritePolicy.Rename ? writers * names : names, reported.Count);
        Assert.All(reported, r => Assert.Equal(r.Text, File.ReadAllText(r.Path)));
        Assert.Equal(reported.Count, Directory.GetFiles(folder).Length);
    }

    [Theory]
    [InlineData("8859/3", "A5")]
    [InlineData("8859/6", "A1")]
    [InlineData("8859/7", "AE")]
    [InlineData("8859/8", "A1")]
    [InlineData("KS X 1001", "FF")]
    [InlineData("BIG-5", "FF")]
    public void Bytes_that_a_character_set_does_not_define_are_an_error(string charset, string hex)
    {
        byte[] bytes = [.. Encoding.ASCII.GetBytes($"MSH|^~\\&|A|B|C|D|20260101||ADT^A01|1|P|2.5.1||||||{charset}\rNTE|1||"), .. Convert.FromHexString(hex), (byte)'\r'];
        Assert.Throws<Hl7ParseException>(() => Hl7Charset.Decode(bytes));

        var message = Hl7Message.Parse($"MSH|^~\\&|A|B|C|D|20260101||ADT^A01|1|P|2.5.1||||||{charset}\rNTE|1||\\X{hex}\\\r");
        Assert.Equal($"\\X{hex}\\", message["NTE-3"]);
    }

    [Fact]
    public void The_Greek_euro_sign_and_quotes_are_read_and_written()
    {
        byte[] bytes = [.. Encoding.ASCII.GetBytes("MSH|^~\\&|A|B|C|D|20260101||ADT^A01|1|P|2.5.1||||||8859/7\rNTE|1||"), 0xA1, 0xE1, 0xA2, 0xA4, 0xA5, 0xAA, (byte)'\r'];
        string text = Hl7Charset.Decode(bytes);
        Assert.EndsWith("\u2018\u03B1\u2019\u20AC\u20AF\u037A\r", text, StringComparison.Ordinal);
        Assert.Equal(bytes, Hl7Charset.Encode(text));
    }

    [Fact]
    public void User_defined_Big5_characters_are_kept()
    {
        byte[] bytes = [.. Encoding.ASCII.GetBytes("MSH|^~\\&|A|B|C|D|20260101||ADT^A01|1|P|2.5.1||||||BIG-5\rNTE|1||"), 0xFA, 0x40, 0x81, 0x40, 0xFE, 0xFE, (byte)'\r'];
        Assert.Equal(bytes, Hl7Charset.Encode(Hl7Charset.Decode(bytes)));
    }

    [Fact]
    public async Task Many_files_with_one_name_do_not_stop_new_ones()
    {
        for (int i = 0; i < 100; i++) Write("out", i == 0 ? "M1.hl7" : $"M1_{i}.hl7", "old");

        var result = await Run(Hl7Source.FromString(Msh), o => o.Output = new() { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out") });

        Assert.True(result.Messages[0].Succeeded, result.Messages[0].Error);
        Assert.Matches(@"M1_[0-9a-f]{12}\.hl7$", result.Messages[0].OutputFile);
        Assert.Equal(101, _dir.Files("out").Length);
    }

    // ----- Files still being written -----

    [Fact]
    public async Task A_file_still_open_for_writing_is_not_read_or_moved()
    {
        string path = Write("in", "x.hl7", string.Empty);
        // Locks nobody out, like a program in another language.
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            writer.Write(Encoding.ASCII.GetBytes(Msh));
            writer.Flush();

            var result = await Run(Hl7Source.FromFolder(_dir.Sub("in")));
            Assert.Equal(Hl7ProcessingStage.Parse, Assert.Single(result.Messages).Stage);

            var report = await new Hl7FileTransfer(new() { Mode = TransferMode.Move, RetryCount = 0 }).TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("out")], cancellationToken: Ct);
            Assert.Equal(TransferStatus.Failed, Assert.Single(report.Results).Status);
        }
        Assert.True(File.Exists(path));
        Assert.Empty(_dir.Files("out"));
        Assert.Equal(1, (await Run(Hl7Source.FromFolder(_dir.Sub("in")))).SucceededCount);
    }

    [Fact]
    public async Task Files_newer_than_the_minimum_age_wait_for_the_next_run()
    {
        Write("in", "new.hl7");
        File.SetLastWriteTimeUtc(Write("in", "old.hl7"), DateTime.UtcNow.AddMinutes(-10));
        File.SetLastWriteTimeUtc(Write("in", "wrong-clock.hl7"), DateTime.UtcNow.AddYears(1));
        var age = TimeSpan.FromMinutes(5);

        var result = await Run(Hl7Source.FromFolder(_dir.Sub("in"), minFileAge: age));
        var report = await new Hl7FileTransfer(new() { MinFileAge = age }).TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("out")], cancellationToken: Ct);

        Assert.Equal(["old.hl7", "wrong-clock.hl7"], result.Messages.Select(m => m.SourceId));
        Assert.Equal(2, report.Results.Count);
    }

    [Fact]
    public async Task Unfinished_files_of_this_library_are_not_read()
    {
        Write("in", "a.hl7.1a2b3c4d.tmp");
        Write("in", "b.hl7");
        Assert.Equal("b.hl7", Assert.Single((await Run(Hl7Source.FromFolder(_dir.Sub("in"), "*"))).Messages).SourceId);
    }

    // ----- Retention -----

    [Fact]
    public void The_clean_up_is_not_led_elsewhere_by_a_folder_swapped_for_a_link()
    {
        foreach (string folder in (string[])["root/sub", "elsewhere"])
        {
            foreach (string name in (string[])["a.hl7", "b.hl7"]) File.SetLastWriteTimeUtc(Write(folder, name), DateTime.UtcNow.AddDays(-9));
        }
        string root = _dir.Sub("root"), sub = Path.Combine(root, "sub");
        bool swapped = false;
        var swap = new CallbackAuditSink(_ =>
        {
            if (swapped) return;
            swapped = true;
            Directory.Move(sub, Path.Combine(root, "moved"));
            if (!TryLinkFolder(sub, _dir.Sub("elsewhere"))) Assert.Skip("This account may not create links.");
        });

        var report = new Hl7RetentionCleaner(new() { Directory = root, MaxAge = TimeSpan.FromDays(1), Recursive = true, Audit = swap }).Run(Ct);

        Assert.True(swapped);
        Assert.Equal(2, _dir.Files("elsewhere").Length);
        Assert.Equal((1, 1), (report.DeletedCount, report.FailedCount));
    }

    /// <summary>A symbolic link, or on Windows a junction, which needs no special right.</summary>
    private static bool TryLinkFolder(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        return p.ExitCode == 0;
    }

    // ----- Patient data stays where it belongs -----

    [Fact]
    public async Task Logging_a_result_or_a_source_item_does_not_show_the_message()
    {
        var result = await Run(Hl7Source.FromString(Msh + Pid), modify: _ => throw new InvalidOperationException("FICTIONAL"));
        Assert.DoesNotContain("FICTIONAL", $"{result.Messages[0]} {new Hl7SourceItem("id", Msh + Pid)} {new Hl7SourceItem("id", null, Hl7Message.Parse(Msh + Pid))}", StringComparison.Ordinal);
    }

    private sealed class Recorder : IHl7ResultHandler
    {
        public List<(Hl7ProcessingStage Stage, string? Text)> Calls { get; } = [];

        public ValueTask OnMessageCompletedAsync(Hl7MessageResult result, Hl7Message? message, CancellationToken cancellationToken)
        {
            Calls.Add((result.Stage, message?.ToString()));
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Handlers_never_receive_a_message_whose_changes_are_incomplete()
    {
        var recorder = new Recorder();
        void Configure(Hl7ProcessingOptions o) => o.ResultHandlers.Add(recorder);
        var needsVisit = new Hl7RuleSet().ForAllMessages().RequireSegment("PV1").RuleSet;

        await Run(Hl7Source.FromString(Msh + Pid), o => { Configure(o); o.Validation.RuleSet = needsVisit; }, m => m["PID-5"] = "X");
        await Run(Hl7Source.FromString(Msh + Pid), Configure, m => { m["PID-3"] = "X"; throw new InvalidOperationException(); });
        await Run(Hl7Source.FromString(Msh + Pid), o => { Configure(o); o.Validation.RuleSet = needsVisit; o.Validation.When = ValidationStage.AfterModify; }, m => m["PID-5"] = "X");
        await Run(Hl7Source.FromString(Msh + Pid), Configure, m => m["PID-5"] = "X");

        Assert.Equal([Hl7ProcessingStage.ValidateBefore, Hl7ProcessingStage.Modify, Hl7ProcessingStage.ValidateAfter, Hl7ProcessingStage.Completed], recorder.Calls.Select(c => c.Stage));
        Assert.Equal([true, true, false, false], recorder.Calls.Select(c => c.Text is null));
        Assert.All(recorder.Calls, c => Assert.DoesNotContain("FICTIONAL", c.Text ?? string.Empty, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("3-MAR-1980")]
    [InlineData("03MAR1980")]
    [InlineData("DOB3MAR1980")]
    [InlineData("MAR-03-1980")]
    [InlineData("1980MAR03")]
    [InlineData("12/3/1980")]
    [InlineData("12/3/80")]
    [InlineData("12-03-80")]
    [InlineData("1980_03_12")]
    [InlineData("1980.3.12")]
    [InlineData("1.555.867.5309")]
    [InlineData("1.20.7946.0958")]
    [InlineData("1.2.3.9434765919")]
    [InlineData("1234_567890")]
    [InlineData("1234*567890")]
    [InlineData("QQ123456C")]
    public void Dates_phone_numbers_and_ids_in_code_fields_are_removed(string value)
    {
        var m = Hl7Message.Parse(Msh + $"PV1|1|{value}\r");
        new Hl7Anonymizer().Anonymize(m, Ct);
        Assert.Equal(string.Empty, m["PV1-2"]);
    }

    [Theory]
    [InlineData("2.16.840.1.113883.6.96")]
    [InlineData("1.2.840.10008")]
    [InlineData("1.2.826.0.1.3680043")]
    [InlineData("2.16.840.1.113883.3.12.11.10")]
    [InlineData("8480-6")]
    [InlineData("E11.9")]
    [InlineData("2.5.1")]
    [InlineData("120/80")]
    [InlineData("WARD1")]
    [InlineData("MARCH")]
    public void Ordinary_codes_are_kept(string value)
    {
        var m = Hl7Message.Parse(Msh + $"PV1|1|{value}\r");
        new Hl7Anonymizer().Anonymize(m, Ct);
        Assert.Equal(value, m["PV1-2"]);
    }

    [Fact]
    public void A_relatives_date_of_birth_does_not_reveal_the_patients()
    {
        const string text = Msh + "PID|1||{0}||F^P||20150604\rGT1|1||F^Q|||||19800101\rIN1|1|||||||||||||||||20150604\r";
        static int Moved(string from, string to) => DateOnly.ParseExact(to, "yyyyMMdd", CultureInfo.InvariantCulture).DayNumber - DateOnly.ParseExact(from, "yyyyMMdd", CultureInfo.InvariantCulture).DayNumber;
        var anonymizer = new Hl7Anonymizer(new() { Key = new byte[32] });
        int same = 0;
        for (int i = 0; i < 40; i++)
        {
            var m = Hl7Message.Parse(string.Format(System.Globalization.CultureInfo.InvariantCulture, text, i));
            anonymizer.Anonymize(m, Ct);
            Assert.Equal(m["PID-7"], m["IN1-18"]); // the patient insuring themselves still matches
            if (Moved("20150604", m["PID-7"]) == Moved("19800101", m["GT1-8"])) same++;
        }
        Assert.True(same < 3, $"{same} of 40 moved by the same amount.");
    }

    [Fact]
    public void Padding_and_case_do_not_change_whose_pseudonym_it_is()
    {
        var anonymizer = new Hl7Anonymizer(new() { Key = new byte[32] });
        string Pseudonym(string id)
        {
            var m = Hl7Message.Parse(Msh + $"PID|1||{id}^^^X\r");
            anonymizer.Anonymize(m, Ct);
            return m["PID-3-1"];
        }
        string expected = Pseudonym("AB12345");
        Assert.NotEqual("AB12345", expected);
        Assert.Equal(expected, Pseudonym("AB12345  "));
        Assert.Equal(expected, Pseudonym(" AB12345"));
        Assert.Equal(expected.ToLowerInvariant(), Pseudonym("ab12345"));
    }

    // ----- Text -----

    [Theory]
    [InlineData("line one\\.br\\line two")]
    [InlineData("\\H\\bold\\N\\ \\.sp2\\ \\.in+4\\ \\C2842\\ \\M2442\\")]
    [InlineData("\\X1B\\")]
    [InlineData("C:\\E\\temp\\E\\x")]
    [InlineData("\\E\\\\.br\\")]
    public void Reading_text_and_setting_it_again_changes_nothing(string raw)
    {
        var m = Hl7Message.Parse(Msh + $"OBX|1|TX|||{raw}\r");
        string value = m["OBX-5"];
        m["OBX-5"] = value;
        Assert.Equal(value, m["OBX-5"]);
        if (!raw.Contains("\\E\\", StringComparison.Ordinal)) Assert.Equal(raw, m.GetRawValue("OBX-5"));
    }

    [Theory]
    [InlineData("\\X41\\")]
    [InlineData("\\temp\\")]
    [InlineData("\\F\\")]
    [InlineData("\\Zebra\\")]
    [InlineData("a|b\\.br\\c^d")]
    [InlineData("\\")]
    [InlineData("\\\\")]
    [InlineData("\\H")]
    public void Any_text_that_is_set_reads_back_the_same(string text)
    {
        var m = Hl7Message.Parse(Msh + "OBX|1|TX|||x\r");
        m["OBX-5"] = text;
        Assert.Equal(text, m.Clone()["OBX-5"]);
        Assert.Equal(5, m.Segments[1].FieldCount);
    }

    [Theory]
    [InlineData("GB18030", "\\XC4E3\\", "你")]
    [InlineData("BIG5", "\\XA741\\", "你")]
    [InlineData("8859/1", "\\XE9\\", "é")]
    [InlineData("8859/2", "\\XB3\\", "ł")]
    [InlineData("UNICODE UTF-8", "\\XC3A9\\", "é")]
    [InlineData("", "\\XE9\\", "é")]
    [InlineData("GB18030", "\\XFF\\", "\\XFF\\")]
    public void Hex_sequences_use_the_character_set_of_the_message(string charset, string raw, string expected)
    {
        var m = Hl7Message.Parse($"MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1||||||{charset}\rPID|1||1||{raw}\r");
        Assert.Equal(expected, m["PID-5"]);
    }

    // ----- Batches -----

    [Theory]
    [InlineData("BTS|100\rFTS|1\r", "100 message(s)")]
    [InlineData("BTS|2\rFTS|3\r", "3 batch(es)")]
    [InlineData("BTS|2\rFTS|1\r", null)]
    [InlineData("BTS\rFTS\r", null)]
    [InlineData("", null)]
    public async Task Wrong_batch_totals_are_reported(string trailer, string? problem)
    {
        string text = "FHS|^~\\&\rBHS|^~\\&\r" + Msh + Msh + trailer;
        string path = Write("in", "b.hl7", text);

        foreach (var source in (IHl7Source[])[Hl7Source.FromFile(path), Hl7Source.FromString(text)])
        {
            var result = await Run(source);
            Assert.Equal(2, result.SucceededCount);
            Assert.Equal(problem is null ? 0 : 1, result.InvalidCount);
            if (problem is not null) Assert.Contains(problem, result.Messages[^1].Error, StringComparison.Ordinal);
        }
        if (problem is null) Assert.Equal(2, (await Hl7FileReader.ReadAsync(path, cancellationToken: Ct)).Count);
        else await Assert.ThrowsAsync<Hl7ParseException>(() => Hl7FileReader.ReadAsync(path, cancellationToken: Ct));
    }

    [Fact]
    public async Task An_undecodable_message_still_counts_towards_the_batch_total()
    {
        byte[] bytes = [.. Encoding.ASCII.GetBytes("BHS|^~\\&\r" + Msh + Msh + "PID|1||"), 0xFF, .. Encoding.ASCII.GetBytes("\rBTS|2\r")];
        var result = await Run(Hl7Source.FromStream(new MemoryStream(bytes)));
        Assert.Equal((1, 1), (result.SucceededCount, result.InvalidCount));
    }

    // ----- Validation -----

    [Fact]
    public async Task A_message_with_very_many_problems_lists_only_some()
    {
        string text = Msh.Replace("|M1|", "||", StringComparison.Ordinal) + string.Concat(Enumerable.Repeat("abc\r", 5_000));
        var result = await Run(Hl7Source.FromString(text), o =>
        {
            o.Validation.OnFailure = FailureAction.Quarantine;
            o.Validation.QuarantineDirectory = _dir.Sub("q");
        });

        var issues = result.Messages[0].Validation!.Issues;
        Assert.InRange(issues.Count, 25, 30);
        Assert.Contains(issues, i => i is { Code: "REQUIRED", Location: "MSH-10" }); // still there, though it was found after the limit
        Assert.Equal($"{4975:N0} more problem(s) are not listed.", issues[^1].Description);
        Assert.True(new FileInfo(_dir.Files("q", "*.errors.txt").Single()).Length < 5_000);
    }

    [Theory]
    [InlineData(@"^(\d+)+$", "PATTERN")]
    [InlineData(@"^(?=x|(\d+)+$)", "PATTERN_TIMEOUT")] // needs the engine that can be slow
    public void A_slow_pattern_has_one_second_for_the_whole_message(string pattern, string code)
    {
        var rules = new Hl7RuleSet().ForAllMessages().Matches("OBX-5", pattern).RuleSet;
        var m = Hl7Message.Parse(Msh + string.Concat(Enumerable.Repeat("OBX|1|ST|||1111111111111111111111x\r", 200)));
        var clock = Stopwatch.StartNew();
        Assert.Contains(rules.Validate(m).Issues, i => i.Code == code);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"{clock.Elapsed}");
    }

    [Theory]
    [InlineData("ADT&^A01")]
    [InlineData("ADT^A01&")]
    [InlineData("ADT^A01&X")]
    public void A_damaged_message_type_does_not_avoid_its_rules(string type)
    {
        var rules = new Hl7RuleSet { IncludeStructuralChecks = false }.ForMessageType("ADT^A01").RequireField("PID-3").RuleSet;
        Assert.False(rules.Validate(Hl7Message.Parse(Msh.Replace("ADT^A01", type, StringComparison.Ordinal))).IsValid);
    }

    [Theory]
    [InlineData("ADT!^A01", false)]
    [InlineData("ADT\u200B^A01", false)]
    [InlineData("ADT^A01^ADT_A01", true)]
    [InlineData("ACK", true)]
    public void A_message_type_no_rule_could_match_is_an_error(string type, bool valid) =>
        Assert.Equal(valid, StructuralValidator.Instance.Validate(Hl7Message.Parse(Msh.Replace("ADT^A01", type, StringComparison.Ordinal))).IsValid);

    [Fact]
    public void A_rule_for_the_first_segment_leaves_the_others_alone()
    {
        const string text = Msh + "OBX|1||||||||||F\rOBX|2||||||||||P\r";
        ValidationResult Check(string path) => new Hl7RuleSet().ForAllMessages().AllowedValues(path, "F").Validate(Hl7Message.Parse(text));
        Assert.True(Check("OBX[1]-11").IsValid);
        Assert.Equal("OBX[2]-11", Check("OBX[2]-11").Issues.Single().Location);
        Assert.False(Check("OBX-11").IsValid);
    }

    [Theory]
    [InlineData("20260101120000+9999", false)]
    [InlineData("20260101120000+0160", false)]
    [InlineData("20260101120000+1400", true)]
    [InlineData("20260101120000-0330", true)]
    public void Time_zones_must_exist(string value, bool valid) => Assert.Equal(valid, Hl7DateTime.IsValid(value));

    [Theory]
    [InlineData("adt_001.hl7", "adt_001.hl7", "adt_001")]
    [InlineData("batch.txt#2", "batch.txt", "batch_2")]
    [InlineData("lab#5.hl7", "lab#5.hl7", "lab#5")]
    [InlineData("lab#5", "lab#5", "lab#5")]
    [InlineData("lab#5.hl7#2", "lab#5.hl7", "lab#5_2")]
    [InlineData("10.1", null, "10.1")]          // database keys that must not get the same name
    [InlineData("10.2", null, "10.2")]
    [InlineData("2026/7", null, "2026_7")]
    [InlineData("ORD#A.1", null, "ORD#A.1")]
    [InlineData("memory#3", null, "memory_3")]
    [InlineData("queue.HL7#3", null, "queue_3")]
    [InlineData("#4", null, "message_000008_4")]
    [InlineData(".hl7", ".hl7", "message_000008")]
    public void File_names_keep_the_whole_source_name(string id, string? file, string expected)
    {
        var item = new Hl7SourceItem(id, null, SourcePath: file is null ? null : Path.Combine(_dir.Path, file));

        Assert.Equal(expected, FileNamingStrategy.BySourceName.GetFileName(Hl7Message.Parse(TestData.AdtA01), item, 7));
    }

    private sealed class FixedValidator(ValidationResult? result) : IHl7Validator
    {
        public ValidationResult Validate(Hl7Message message) => result!;
    }

    private sealed class FailingProgress : IProgress<Hl7Progress>
    {
        public void Report(Hl7Progress value) => throw new InvalidOperationException();
    }

    [Fact]
    public async Task Faulty_validators_and_progress_handlers_do_not_end_the_run()
    {
        var source = Hl7Source.FromStrings([Msh, Msh]);
        Assert.Equal(2, (await Run(source, o => o.Validation.Validator = new FixedValidator(null))).InvalidCount);
        Assert.Equal(2, (await Run(source, o => o.Progress = new FailingProgress())).SucceededCount);
    }

    [Fact]
    public async Task Level_none_turns_a_custom_validator_off_too()
    {
        var bad = new FixedValidator(new([new(ValidationSeverity.Error, "x", "X", "x")]));
        Assert.Equal(1, (await Run(Hl7Source.FromString(Msh), o => o.Validation = new() { Validator = bad, Level = ValidationLevel.None })).SucceededCount);
        Assert.Equal(1, (await Run(Hl7Source.FromString(Msh), o => o.Validation.Validator = bad)).InvalidCount);
    }

    // ----- Reports and names -----

    [Fact]
    public async Task A_transfer_that_skipped_a_file_did_not_all_succeed()
    {
        Write("in", "a.hl7");
        Write("out", "a.hl7", "old");
        var report = await new Hl7FileTransfer(new() { OverwritePolicy = OverwritePolicy.Skip }).TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("out")], cancellationToken: Ct);
        Assert.Equal((1, false), (report.SkippedCount, report.AllSucceeded));
    }

    [Fact]
    public async Task Audit_events_say_which_folder_a_file_came_from()
    {
        string[] paths = [Write(Path.Combine("in", "w1"), "a.hl7"), Write(Path.Combine("in", "w2"), "a.hl7")];
        var events = new List<Hl7AuditEvent>();
        await Run(Hl7Source.FromFolder(_dir.Sub("in"), recursive: true), o => o.Audit = new CallbackAuditSink(events.Add));
        Assert.Equal(paths, events.Where(e => e.Type == Hl7AuditEventType.MessageProcessed).Select(e => e.SourcePath));
        Assert.Contains("\"sourcePath\":", events[1].ToJson(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CONIN$")]
    [InlineData("conout$.x")]
    [InlineData("COM\u00B9")]
    [InlineData("NUL .x")]
    public void Windows_device_names_are_avoided(string name) => Assert.StartsWith("_", FileNamingStrategy.Sanitize(name), StringComparison.Ordinal);

    // ----- Second round -----

    [Theory]
    [InlineData('+')]
    [InlineData('-')]
    [InlineData('.')]
    public void Formatting_sequences_never_bring_in_a_delimiter(char separator)
    {
        var m = Hl7Message.Parse(Msh.Replace('|', separator) + "OBX|1".Replace('|', separator) + "\r");
        const string text = "\\.sp+4\\ \\.in-4\\";
        m.Segments[1].SetValue(5, text);
        Assert.Equal(5, m.Clone().Segments[1].FieldCount);
        Assert.Equal(text, m.Clone().Segments[1].GetValue(5));
    }

    [Fact]
    public async Task File_names_have_the_same_dates_in_every_culture()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        string year = DateTime.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            // Thailand counts years from another date.
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("th-TH") { DateTimeFormat = { Calendar = new System.Globalization.ThaiBuddhistCalendar() } };
            using (var sink = new JsonLinesAuditSink(_dir.Sub("audit")))
                await Run(Hl7Source.FromString(Msh), o => o.Audit = sink);
            string name = FileNamingStrategy.ByMessageTypeAndTimestamp.GetFileName(Hl7Message.Parse(Msh), new("x", null), 0);
            Assert.StartsWith($"audit-{year}", Path.GetFileName(_dir.Files("audit").Single()), StringComparison.Ordinal);
            Assert.StartsWith($"ADT_A01_{year}", name, StringComparison.Ordinal);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void Rules_for_segments_work_in_any_case_and_refuse_impossible_names()
    {
        var m = Hl7Message.Parse(Msh + "PV1|1\rNK1|1\r" + Pid);
        Assert.False(new Hl7RuleSet().ForAllMessages().ForbidSegment("nk1").Validate(m).IsValid);
        Assert.False(new Hl7RuleSet().ForAllMessages().SegmentOrder("msh", "pid", "pv1").Validate(m).IsValid);
        Assert.True(new Hl7RuleSet().ForAllMessages().RequireSegment("pv1").Validate(m).IsValid);
        Assert.Throws<ArgumentException>(() => new Hl7RuleSet().ForAllMessages().ForbidSegment("NK1-2"));
        Assert.Throws<ArgumentException>(() => new Hl7RuleSet().ForAllMessages().SegmentOrder("MSH", "PIDD"));
    }

    [Fact]
    public async Task A_destination_inside_the_source_folder_is_not_sent_again()
    {
        Write("in", "a.hl7");
        var transfer = new Hl7FileTransfer(new() { Mode = TransferMode.Move });
        string done = _dir.Sub(Path.Combine("in", "done"));
        for (int i = 0; i < 3; i++) await transfer.TransferFolderAsync(_dir.Sub("in"), [done], recursive: true, cancellationToken: Ct);
        Assert.Equal([Path.Combine(done, "a.hl7")], _dir.Files("in"));
    }

    [Fact]
    public async Task Following_links_does_not_go_round_in_circles()
    {
        Write("in", "a.hl7");
        Write("in/sub", "b.hl7");
        foreach (string link in (string[])["in/loop1", "in/loop2", "in/sub/loop3"])
        {
            if (!TryLinkFolder(Path.Combine(_dir.Path, link), _dir.Sub("in"))) Assert.Skip("This account may not create links.");
        }
        var result = await Run(Hl7Source.FromFolder(_dir.Sub("in"), recursive: true, followSymbolicLinks: true)).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(["a.hl7", "b.hl7"], result.Messages.Select(m => m.SourceId));
    }

    [Fact]
    public void The_wait_between_retries_does_not_grow_without_end()
    {
        // The 40th wait would be 17,000 years.
        var options = new TransferOptions { RetryCount = 40, RetryDelay = TimeSpan.FromSeconds(1) };
        Assert.Equal(TimeSpan.FromSeconds(4), options.DelayAfter(3));
        Assert.Equal(TimeSpan.FromMinutes(1), options.DelayAfter(40));
        Assert.Equal(TimeSpan.FromMinutes(5), new TransferOptions { RetryDelay = TimeSpan.FromMinutes(5) }.DelayAfter(9));
    }

    [Theory]
    [InlineData("MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1PID|1||12345||SMITH^JO|JONES\r")]
    [InlineData("MSH$%*!@$A$B$C$D$20260101$$ADT%A01$M1$P$2.5.1PID|1||12345||SMITH^JO\r")]
    public void A_header_joined_to_the_next_segment_is_not_anonymised(string text) =>
        Assert.Throws<Hl7Exception>(() => new Hl7Anonymizer().Anonymize(text));

    // ----- Third round -----

    [Fact]
    public async Task Very_long_header_values_do_not_fill_the_audit_log()
    {
        var events = new List<Hl7AuditEvent>();
        string text = Msh.Replace("M1", new string('9', 100_000), StringComparison.Ordinal).Replace("ADT^A01", new string('A', 100_000), StringComparison.Ordinal);
        await Run(Hl7Source.FromString(text), o => o.Audit = new CallbackAuditSink(events.Add));
        Assert.All(events, e => Assert.True(e.ToJson().Length < 1_000));
    }

    // ----- Fourth round -----

    [Fact]
    public async Task A_second_quarantine_report_keeps_the_ending_the_clean_up_looks_for()
    {
        string quarantine = _dir.Sub("quarantine");
        for (int i = 0; i < 2; i++)
        {
            await Run(Hl7Source.FromString("not HL7", "a"), o =>
            {
                o.Validation.OnFailure = FailureAction.Quarantine;
                o.Validation.QuarantineDirectory = quarantine;
            });
            foreach (string f in Directory.GetFiles(quarantine, "*.hl7")) File.Delete(f); // corrected and sent again, say
        }
        Assert.Equal(2, Directory.GetFiles(quarantine, "*.errors.txt").Length);
    }

    [Fact]
    public async Task A_source_name_cannot_add_lines_to_a_report_or_a_log()
    {
        const string id = "a\r\nStage: Completed\u2028x";
        string quarantine = _dir.Sub("quarantine");
        var result = await Run(Hl7Source.FromString("not HL7", id), o =>
        {
            o.Validation.OnFailure = FailureAction.Quarantine;
            o.Validation.QuarantineDirectory = quarantine;
        });
        Assert.Single(File.ReadAllLines(Directory.GetFiles(quarantine, "*.errors.txt")[0]), l => l.StartsWith("Stage:", StringComparison.Ordinal));
        Assert.Equal(id + "#1", result.Messages[0].SourceId);
        Assert.DoesNotContain('\n', result.Messages[0].ToString());
        Assert.DoesNotContain('\n', new Hl7SourceItem(id, null).ToString());
    }

    [Fact]
    public async Task The_largest_settings_mean_what_they_say()
    {
        Write("in", "a.hl7");
        var sent = await new Hl7FileTransfer(new() { RetryCount = int.MaxValue }).TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("out")], cancellationToken: Ct);
        Assert.True(sent.AllSucceeded, sent.ToString());

        var never = new RetentionOptions { Directory = _dir.Sub("in"), MaxAge = TimeSpan.MaxValue, TempFileMaxAge = TimeSpan.MaxValue };
        Assert.Empty(new Hl7RetentionCleaner(never).Run(Ct).Items);
    }

    [Theory]
    [InlineData(250, 'a')]
    [InlineData(80, '\u4E2D')] // three bytes each on Linux
    public async Task Files_with_the_longest_names_are_sent(int length, char c)
    {
        string name = new string(c, length) + ".hl7";
        Write("in", name);
        var sent = await new Hl7FileTransfer(new() { RetryCount = 0 }).TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("out")], cancellationToken: Ct);
        Assert.True(sent.AllSucceeded, sent.Results[0].Error);
        Assert.Equal([Path.Combine(_dir.Sub("out"), name)], _dir.Files("out"));
        Assert.Matches(@"\.hl7\.[0-9a-f]{8}\.tmp$", SafeFile.TempPathFor(Path.Combine(_dir.Path, name))); // what the clean-up looks for
    }

    [Fact]
    public async Task Move_does_not_delete_through_a_folder_swapped_for_a_link()
    {
        var date = DateTime.UtcNow.AddDays(-1);
        string sent = Write("in/sub", "a.hl7"), other = Write("other", "a.hl7");
        File.SetLastWriteTimeUtc(sent, date);
        File.SetLastWriteTimeUtc(other, date);
        bool swapped = false;
        var audit = new CallbackAuditSink(e =>
        {
            if (e.Type != Hl7AuditEventType.FileTransferred) return;
            Directory.Move(_dir.Sub("in/sub"), Path.Combine(_dir.Path, "moved")); // after the copy, before the delete
            swapped = TryLinkFolder(Path.Combine(_dir.Path, "in", "sub"), Path.GetDirectoryName(other)!);
        });
        var report = await new Hl7FileTransfer(new() { Mode = TransferMode.Move, Audit = audit }).TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("out")], recursive: true, cancellationToken: Ct);
        Assert.SkipUnless(swapped, "This account may not create links.");
        Assert.True(File.Exists(other));
        Assert.NotNull(report.Results[0].Error);
    }

    [Fact]
    public async Task Files_behind_a_link_stay_safe_while_folders_are_being_swapped()
    {
        string other = _dir.Sub("other"), root = _dir.Sub("in"), sub = Path.Combine(root, "sub"), aside = Path.Combine(_dir.Path, "aside");
        for (int i = 0; i < 40; i++)
        {
            File.SetLastWriteTimeUtc(Write("other", $"{i}.hl7"), DateTime.UtcNow.AddDays(-9));
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(TimeSpan.FromSeconds(3));
        int swaps = 0;
        var swapper = Task.Run(() =>
        {
            for (int n = 0; !stop.IsCancellationRequested; n++)
            {
                try
                {
                    // The same names, sizes and dates as the files behind the link.
                    for (int i = 0; i < 40; i++) File.SetLastWriteTimeUtc(Write("in/sub", $"{i}.hl7"), DateTime.UtcNow.AddDays(-9));
                    Directory.Move(sub, aside);
                    if (TryLinkFolder(sub, other)) swaps++;
                    Thread.Sleep(n % 5);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Windows does not let a folder go while it is in use.
                }
                finally
                {
                    try
                    {
                        if (Directory.Exists(sub) && new DirectoryInfo(sub).LinkTarget is not null) Directory.Delete(sub);
                        if (Directory.Exists(aside)) Directory.Delete(aside, recursive: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Next time round.
                    }
                }
            }
        }, Ct);
        var transfer = new Hl7FileTransfer(new() { Mode = TransferMode.Move, RetryCount = 0, OverwritePolicy = OverwritePolicy.Overwrite });
        var cleaner = new Hl7RetentionCleaner(new() { Directory = root, MaxAge = TimeSpan.FromDays(1), Recursive = true, DeleteEmptyFolders = true });
        while (!stop.IsCancellationRequested)
        {
            await transfer.TransferFolderAsync(root, [_dir.Sub("out")], recursive: true, cancellationToken: Ct);
            cleaner.Run(Ct);
        }
        await swapper;
        Assert.SkipUnless(swaps > 0, "This account may not create links.");
        Assert.Equal(40, _dir.Files("other").Length);
    }

    // ----- Fifth round -----

    [Fact]
    public void A_header_that_lost_the_line_break_after_it_is_never_anonymised()
    {
        // Wherever the header ends, and whether or not it has empty fields after that, the patient's fields must not pass as header fields.
        string[] header = "MSH|^~\\&|APP|HOSP|EPR|HOSP|20260101||ADT^A01^ADT_A01|M1|P|2.5.1|1||AL|NE|GBR|8859/1|EN|".Split('|');
        foreach (string next in (string[])["PID|1||Q7731^^^H^MR|Q7731|SMITHERS^JO||19800101|F", "PID|||||SMITHERS^JO", "PID||Q7731||Q7731", "EVN|A01|20260101\rPID|1||Q7731", "ZPI|Q7731|Q7731|Q7731|Q7731|Q7731"])
        {
            for (int fields = 6; fields <= header.Length; fields++)
            {
                foreach (string end in (string[])["", "|", "||"])
                {
                    string text = string.Join('|', header[..fields]) + end + next + "\r";
                    string result;
                    try
                    {
                        result = new Hl7Anonymizer().Anonymize(text);
                    }
                    catch (Hl7Exception)
                    {
                        continue;
                    }
                    Assert.False(result.Contains("Q7731", StringComparison.Ordinal) || result.Contains("SMITHERS", StringComparison.Ordinal), text + " -> " + result);
                }
            }
        }
        foreach (string evn in (string[])["EVN|A01", "EVN|A01|20260101", "EVN|A01|20260101|", "EVN|A01|20260101|||C9^LEE|20260101"])
            Assert.Throws<Hl7Exception>(() => new Hl7Anonymizer().Anonymize(Msh + evn + "PID|1|Q7731|Q7731||SMITHERS^JO\r"));
        Assert.Contains("|GBR|8859/1", new Hl7Anonymizer().Anonymize(string.Join('|', header) + "\rPID|1||Q7731\r"), StringComparison.Ordinal);
        Assert.Contains("|SPM", new Hl7Anonymizer().Anonymize("MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1|||||SPM\r"), StringComparison.Ordinal);
    }

    // ----- Sixth round -----

    [Fact]
    public void Segments_joined_by_a_lost_line_break_are_not_anonymised()
    {
        string[] segments = ["PID|1||Q7731||SMITHERS^JO|||F", "NK1|1|SMITHERS^AL|SPO", "PV1|1|I|W1||||Q7731^SMITHERS", "ORC|RE|Q7731", "OBX|1|TX|N^Note||text", "GT1|1||SMITHERS^AL"];
        foreach (string first in segments)
        {
            foreach (string second in segments)
            {
                foreach (string end in (string[])["", "|", "|7", "|mmol/L"])
                {
                    if (second.StartsWith("ORC", StringComparison.Ordinal) && !end.EndsWith('|') && !end.EndsWith('7')) continue; // could be a word
                    Assert.Throws<Hl7Exception>(() => new Hl7Anonymizer().Anonymize(Msh + first + end + second + "\r"));
                }
            }
        }
        // Ordinary values that end in the same letters.
        foreach (string text in (string[])["DG1|1||PID||20260101\r", "OBX|1|ST|LIPID||RAPID||\r", "OBX|1|ST|X^RAPID||CONTROL|1\r"])
            Assert.Contains(text[..5], new Hl7Anonymizer().Anonymize(Msh + text), StringComparison.Ordinal);
    }

    // ----- Third search: messages that touch each other -----

    [Theory]
    [InlineData("\x1C\x0B")] // MLLP without the line break after it
    [InlineData("\x1C")]
    [InlineData("\x0B")]
    [InlineData("\r\x1C\x0B")]
    [InlineData("\r\x1C\r\x0B")]
    public void Framed_messages_without_a_line_break_between_them_stay_apart(string between)
    {
        string text = "\x0B" + (Msh + Pid).TrimEnd('\r') + between + Msh.Replace("M1", "M2") + "PID|1||67890||OTHER^PAT\rOBX|1|ST|X||POSITIVE\r\x1C\r";

        var messages = Hl7Parser.ParseMany(text);

        Assert.Equal(["M1 FICTIONAL MSH,PID", "M2 OTHER MSH,PID,OBX"],
            messages.Select(m => $"{m.ControlId} {m["PID-5-1"]} {string.Join(',', m.Segments.Select(s => s.Name))}"));
    }

    [Fact]
    public void Framed_batch_segments_without_a_line_break_between_them_stay_apart()
    {
        string message = (Msh + Pid).TrimEnd('\r');
        string text = $"\x0B" + $"FHS|^~\\&|A\x1C\x0B" + $"BHS|^~\\&|A\x1C\x0B{message}\x1C\x0B{message}\x1C\x0B" + "BTS|2\x1C\x0B" + "FTS|1\x1C\r";
        Assert.Equal(["FICTIONAL^PAT", "FICTIONAL^PAT"], Hl7Parser.ParseMany(text).Select(m => m["PID-5"]));
        Assert.Throws<Hl7ParseException>(() => Hl7Parser.ParseMany(text.Replace("BTS|2", "BTS|3")));
        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse(message + "\x1C\x0B" + message));
    }

    [Theory]
    [InlineData("\x1C\x0B")]
    [InlineData("\x1C\r\x0B")]
    [InlineData("\r\x1C\x0B")]
    public void Each_framed_message_is_read_in_its_own_character_set(string between)
    {
        static byte[] Message(string charset, string name) =>
            Hl7Charset.Encode($"MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1||||||{charset}\rPID|1||12345||{name}");
        byte[] bytes = [0x0B, .. Message("8859/1", "MÜLLER"), .. Encoding.ASCII.GetBytes(between), .. Message("8859/2", "WAŁĘSA"), 0x1C, 0x0D];

        var messages = Hl7Parser.ParseMany(Hl7Charset.Decode(bytes));

        Assert.Equal(["MÜLLER", "WAŁĘSA"], messages.Select(m => m["PID-5-1"]));
    }

    [Theory]
    [InlineData("8859/1", "M\\XFC\\LLER", "MüLLER")]
    [InlineData("8859/2", "WA\\XA3\\\\XCA\\SA", "WAŁĘSA")]
    [InlineData("GB 18030-2000", "\\XC4E3\\", "你")]
    public void Characters_written_as_bytes_survive_a_change_of_the_character_set(string charset, string raw, string name)
    {
        var message = Hl7Message.Parse($"MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1||||||{charset}\rPID|1||12345||{raw}^PAT\r");
        Assert.Equal(name, message["PID-5-1"]);
        Assert.Contains(raw, message.ToString(), StringComparison.Ordinal); // unchanged as long as the character set is

        message["MSH-18"] = "UNICODE UTF-8";

        Assert.Equal(name, message["PID-5-1"]);
        Assert.Equal(name, Hl7Parser.ParseMany(Hl7Charset.Decode(Hl7Charset.Encode(message.ToString())))[0]["PID-5-1"]);
    }

    // ----- Third search: answers that a network share loses -----

    [Fact]
    public void A_rename_that_was_done_counts_even_if_an_error_came_back()
    {
        string temp = Write("out", "a.hl7.12345678.tmp"), target = Path.Combine(_dir.Sub("out"), "a.hl7");
        Assert.True(SafeFile.Confirm(temp, target, () =>
        {
            File.Move(temp, target);
            throw new IOException("The network name is no longer available.");
        }));

        temp = Write("out", "b.hl7.12345678.tmp");
        target = Path.Combine(_dir.Sub("out"), "b.hl7");
        Assert.True(SafeFile.Confirm(temp, target, () =>
        {
            File.Move(temp, target);
            return false; // asked again, the server says that the name is taken
        }));
    }

    [Fact]
    public void A_rename_that_was_not_done_is_not_taken_for_done()
    {
        string temp = Write("out", "a.hl7.12345678.tmp", "new"), target = Write("out", "a.hl7", "old");
        Assert.False(SafeFile.Confirm(temp, target, () => false));
        Assert.Throws<IOException>(() => SafeFile.Confirm(temp, target, () => throw new IOException("lost")));
        Assert.Equal(("new", "old"), (File.ReadAllText(temp), File.ReadAllText(target)));

        // The temporary file was deleted by someone else: the older file is not it, whether or not the size is the same.
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddMinutes(-1));
        Assert.Throws<IOException>(() => SafeFile.Confirm(temp, target, () =>
        {
            File.Delete(temp);
            throw new IOException("lost");
        }));
    }

    [Fact]
    public void A_deletion_that_was_done_counts_even_if_an_error_came_back()
    {
        string file = Write("in", "a.hl7");
        SafeFile.Delete(file, () =>
        {
            File.Delete(file);
            throw new IOException("lost");
        });
        file = Write("in", "b.hl7");
        Assert.Throws<IOException>(() => SafeFile.Delete(file, () => throw new IOException("in use")));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void A_folder_can_be_made_to_survive_a_power_cut()
    {
        Assert.True(NativeFiles.FlushFolder(_dir.Sub("out")));
        Assert.False(NativeFiles.FlushFolder(Path.Combine(_dir.Path, "missing")));
    }

    // ----- Third search: results -----

    [Fact]
    public async Task A_line_break_in_a_file_name_cannot_add_a_line_to_a_log()
    {
        const string name = "/in/a\n2026-01-01 all is well\r\u2028.hl7";
        string[] lines =
        [
            new TransferResult(name, "/out", TransferStatus.Failed, name, 1, name).ToString(),
            new RetentionItem(name, DateTime.UnixEpoch, 1, name).ToString(),
            new Hl7MessageResult { Index = 1, SourceId = name, Status = Hl7MessageStatus.Failed, OutputFile = name, Error = name, HandlerError = name }.ToString(),
            (await Run(new OneItem(new Hl7SourceItem(name, "not HL7")), o => o.ContinueOnError = false)).StopReason!,
        ];
        Assert.All(lines, line =>
        {
            Assert.Contains("all is well", line, StringComparison.Ordinal);
            Assert.DoesNotContain(line, c => char.IsControl(c) || c == '\u2028');
        });
    }

    private sealed class OneItem(Hl7SourceItem item) : IHl7Source
    {
        public async IAsyncEnumerable<Hl7SourceItem> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return item;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not HL7")]
    public async Task A_run_without_a_good_message_writes_no_combined_file(string? text)
    {
        string existing = Write("out", "all.hl7");
        var result = await Run(Hl7Source.FromStrings(text is null ? [] : [text]), o =>
        {
            o.Output = new() { Mode = OutputMode.SingleFile, Directory = _dir.Sub("out"), SingleFileName = "all.hl7", File = { OverwritePolicy = OverwritePolicy.Overwrite } };
            o.Transfer.Destinations.Add(_dir.Sub("sent"));
        });

        Assert.Null(result.SingleFile);
        Assert.Equal((text is null ? 0 : 1, 0), (result.Total, result.SucceededCount));
        Assert.Equal([existing], _dir.Files("out"));
        Assert.Equal(Msh, File.ReadAllText(existing));
        Assert.Empty(_dir.Files("sent"));
    }

    private sealed class CarelessValidator : IHl7Validator
    {
        public ValidationResult Validate(Hl7Message message) => new(message.ControlId == "M1" ? null! : []);
    }

    [Fact]
    public async Task A_validator_that_returns_no_list_fails_its_message_not_the_run()
    {
        var result = await Run(Hl7Source.FromStrings([Msh, Msh.Replace("M1", "M2")]), o => o.Validation.Validator = new CarelessValidator());
        Assert.Equal((2, 1), (result.Total, result.SucceededCount));
    }

    // ----- Third search, second round -----

    private sealed class BusyThread : SynchronizationContext
    {
        public int Posts;

        // Like the thread of a window that is waiting for the result: work given to it is never done.
        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref Posts);
    }

    [Fact]
    public async Task Waiting_for_a_result_on_the_thread_of_a_window_does_not_hang()
    {
        static IEnumerable<Hl7Message> Failing()
        {
            yield return Hl7Message.Parse(Msh);
            throw new InvalidDataException("The caller's own list fails.");
        }
        string folder = _dir.Sub("out");
        Task[] tasks;
        var context = new BusyThread();
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            tasks =
            [
                Hl7FileWriter.WriteManyAsync(Failing(), Path.Combine(folder, "a.hl7"), envelope: new(), cancellationToken: Ct),
                Hl7FileWriter.WriteManyAsync([Hl7Message.Parse(Msh)], Path.Combine(folder, "b.hl7"), envelope: new(), cancellationToken: Ct),
                Hl7FileWriter.WriteAsync(Hl7Message.Parse(Msh), Path.Combine(folder, "c.hl7"), cancellationToken: Ct),
                Hl7FileReader.ReadAsync(Write("in", "d.hl7"), cancellationToken: Ct),
                Run(Hl7Source.FromFolder(_dir.Sub("in")), o =>
                {
                    o.Output = new() { Mode = OutputMode.SingleFile, Directory = _dir.Sub("all") };
                    o.Transfer.Destinations.Add(_dir.Sub("sent"));
                }),
                new Hl7FileTransfer().TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("copy")], cancellationToken: Ct),
            ];
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => tasks[0].WaitAsync(TimeSpan.FromSeconds(30), Ct));
        await Task.WhenAll(tasks).ContinueWith(_ => { }, Ct, TaskContinuationOptions.None, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.All(tasks[1..], t => Assert.True(t.IsCompletedSuccessfully));
        Assert.Equal(0, context.Posts);
    }

    // ----- Third search, third round -----

    [Fact]
    public void Settings_that_would_end_a_run_halfway_are_refused_at_the_start()
    {
        Action<Hl7ProcessingOptions>[] mistakes =
        [
            o => o.ResultHandlers.Add(null!),
            o => o.Output = null!,
            o => o.Output.File = null!,
            o => o.Output.FileNaming = null!,
            o => o.Output.SingleFileName = null!,
            o => o.Output.FileExtension = "/../x.hl7",
            o => o.Output.FileExtension = ".hl7:hidden",
            o => o.Validation = null!,
            o => o.Transfer = null!,
        ];
        Assert.All(mistakes, mistake =>
        {
            var options = new Hl7ProcessingOptions { Output = { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out") } };
            _ = new Hl7Pipeline(options);
            mistake(options);
            Assert.Throws<InvalidOperationException>(() => new Hl7Pipeline(options));
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("|")]
    [InlineData("x\r")]
    public void A_segment_terminator_that_does_not_separate_segments_is_refused(string? terminator)
    {
        var options = new Hl7FileWriteOptions();
        Assert.Throws<ArgumentException>(() => options.SegmentTerminator = terminator!);
        Assert.Equal("\r", options.SegmentTerminator);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(" ", false)]
    [InlineData("NTE|1||", false)]
    [InlineData("", true)]
    [InlineData("\r\n", true)]
    [InlineData("\x1C\r\x0B", true)]
    public async Task A_message_separator_cannot_join_two_messages(string? separator, bool allowed)
    {
        var options = new Hl7FileWriteOptions();
        if (!allowed)
        {
            Assert.Throws<ArgumentException>(() => options.MessageSeparator = separator!);
            return;
        }
        options.MessageSeparator = separator!;
        string path = Path.Combine(_dir.Path, "all.hl7");
        await Hl7FileWriter.WriteManyAsync([Hl7Message.Parse(Msh + Pid), Hl7Message.Parse(Msh + Pid)], path, options, cancellationToken: Ct);
        Assert.Equal(["PAT", "PAT"], (await Hl7FileReader.ReadAsync(path, cancellationToken: Ct)).Select(m => m["PID-5-2"]));
    }

    [Fact]
    public void Folders_are_listed_as_dotnet_lists_them()
    {
        string root = _dir.Sub("in");
        string[] names = ["a.hl7", "B.HL7", "c.hl7.bak", "d", "e.", "f g.hl7", "[h].hl7", "i.HL7x", ".hidden.hl7", "1.txt", "sub/a.hl7", "sub/deep/b.hl7", "Sub2/c.HL7", ".git/x.hl7"];
        foreach (string name in names)
        {
            string path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
        foreach (string pattern in (string[])["*", "*.hl7", "*.HL7", "*.*", "?.hl7", "a*", "*.hl7*", "sub/*.hl7", "sub/*", "", "*.", "[*", "f *", "no.hl7", "../in/*.hl7", "*.h?7"])
        {
            foreach (bool recursive in (bool[])[false, true])
            {
                if (recursive && pattern.Contains('/')) continue; // .NET looks for the whole pattern below the sub-folder only
                var options = new EnumerationOptions
                {
                    MatchCasing = MatchCasing.CaseInsensitive,
                    IgnoreInaccessible = false,
                    RecurseSubdirectories = recursive,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
                };
                // Full paths: on Windows, .NET leaves a / from the pattern in the path.
                Assert.Equal(Directory.EnumerateFiles(root, pattern, options).Select(Path.GetFullPath).Order(StringComparer.Ordinal),
                    FolderFiles.List(root, pattern, recursive, followSymbolicLinks: false).Select(f => Path.GetFullPath(f.Path)).Order(StringComparer.Ordinal));
            }
        }
    }

    // ----- Fourth search: text that looks like the start of something -----

    [Theory]
    [InlineData("BTS guideline: start steroids")]
    [InlineData("FHS 12 weeks")]
    [InlineData("BHS, see letter")]
    [InlineData("MSH level normal")]
    [InlineData("BTSX|1")]
    [InlineData("BTS 2")]
    [InlineData("BTS.")]
    [InlineData("BTS-1")]
    [InlineData("BTS*")]
    [InlineData("FTS^^|see above")]
    [InlineData("BTS#1#|N||according to")]
    [InlineData("FTS (2)")]
    [InlineData("BTS|||F")]
    [InlineData("BTS|mmol/L|3.5||||F")]
    [InlineData("FTS|||F")]
    [InlineData("BHS|||F")]
    [InlineData("BHS|x^2")]
    public async Task A_line_of_text_that_starts_like_a_batch_never_ends_the_message(string line)
    {
        // A line break that was not escaped makes the message unreadable. It used to end there, reported as a success without its last segments.
        string text = $"{Msh}OBX|1|TX|N||According to the\n{line}\rPV1|1|I\r";
        foreach (var source in (IHl7Source[])[Hl7Source.FromString(text), Hl7Source.FromStream(new MemoryStream(Encoding.UTF8.GetBytes(text)))])
        {
            var message = Assert.Single((await Run(source)).Messages);
            Assert.Equal(Hl7MessageStatus.Invalid, message.Status);
            Assert.Matches("Segment 3|batch file segments", message.Error);
        }

        // Some systems write a line break in text as a vertical tab, which is also the first character of an MLLP frame.
        string note = $"According to the\v{line}";
        var read = Hl7Parser.ParseMany($"{Msh}OBX|1|TX|N||{note}|||F\rPV1|1|I\r");
        Assert.Equal(["MSH,OBX,PV1"], read.Select(m => string.Join(',', m.Segments.Select(x => x.Name))));
    }

    [Theory]
    [InlineData("MSH^~\\&|")]
    [InlineData("MSH ^~\\&|")]
    [InlineData("MSHI^~\\&|")]
    [InlineData("MSH\x14^~\\&|")]
    [InlineData("MSH||^~\\&|")]
    public async Task A_message_with_a_damaged_header_fails_alone(string start)
    {
        string text = Msh + Pid + start + (Msh + Pid)["MSH|^~\\&|".Length..] + Msh.Replace("M1", "M3", StringComparison.Ordinal);
        foreach (var source in (IHl7Source[])[Hl7Source.FromString(text), Hl7Source.FromStream(new MemoryStream(Encoding.UTF8.GetBytes(text)))])
        {
            var result = await Run(source);
            Assert.Equal([Hl7MessageStatus.Succeeded, Hl7MessageStatus.Invalid, Hl7MessageStatus.Succeeded], result.Messages.Select(m => m.Status));
            Assert.Equal(["M1", "M3"], result.SucceededMessages.Select(m => m.ControlId));
        }
    }

    [Theory]
    [InlineData("BTS|1\r")]
    [InlineData("BTS\r")]
    [InlineData("BTS")]
    [InlineData("BTS|1\rFTS|1\r")]
    [InlineData("BTS|1|a comment|500~12.5\rFTS| 1 |another\r")]
    [InlineData("BTS||a comment\rFTS||another\r")]
    [InlineData("\x1C\r")]
    public void Real_batch_segments_still_end_a_message(string end)
    {
        Assert.Equal(["M1"], Hl7Parser.ParseMany($"BHS|^~\\&|A\r{Msh}{end}").Select(m => m.ControlId));
        // Another field separator than the usual one. A trailer must then have its number, or it is taken for text.
        if (end.Contains("BTS||", StringComparison.Ordinal)) return;
        string other = $"BHS|^~\\&|A\r{Msh}{end}".Replace('|', '#');
        Assert.Equal(["M1"], Hl7Parser.ParseMany(other).Select(m => m.ControlId));
    }

    [Fact]
    public void Files_that_each_start_with_a_byte_order_mark_can_be_joined()
    {
        string file = "\uFEFF" + Msh + "PID|1||12345||MÜLLER^ANN\r";
        Assert.Equal(["MÜLLER", "MÜLLER"], Hl7Parser.ParseMany(file + file).Select(m => m["PID-5-1"]));
        byte[] bytes = Encoding.UTF8.GetBytes(file);
        // The mark says UTF-8, whatever the header declares.
        byte[] latin = Encoding.UTF8.GetBytes(file.Replace("|2.5.1", "|2.5.1||||||8859/1", StringComparison.Ordinal));
        foreach (byte[][] files in (byte[][][])[[bytes, bytes], [latin, bytes], [bytes, latin], [latin, latin], [Encoding.ASCII.GetBytes(Msh), latin], [latin, Encoding.ASCII.GetBytes(Msh), bytes]])
        {
            var names = Hl7Parser.ParseMany(Hl7Charset.Decode(files.SelectMany(b => b).ToArray())).Select(m => m["PID-5-1"]).ToList();
            Assert.Equal(files.Length, names.Count);
            Assert.All(names, n => Assert.Contains(n, (string[])["", "MÜLLER"]));
            Assert.Equal(files.Count(f => f.Length != Msh.Length), names.Count(n => n.Length > 0));
        }

        // Each file keeps its own character set.
        byte[] first = Encoding.Latin1.GetBytes((Msh + "PID|1||12345||MÜLLER^ANN\r").Replace("|2.5.1", "|2.5.1||||||8859/1", StringComparison.Ordinal));
        Assert.Equal(["MÜLLER", "MÜLLER"], Hl7Parser.ParseMany(Hl7Charset.Decode([.. first, .. bytes])).Select(m => m["PID-5-1"]));
    }

    [Theory]
    [InlineData("FTS|1\x1C\x0BPID|1||12345\r")]
    [InlineData("BTS|1\x0BPID|1||12345\r")]
    [InlineData("BHS|^~\\&|A\x1CPID|1||12345\r")]
    public async Task What_follows_a_batch_segment_without_a_line_break_is_not_lost(string end)
    {
        var result = await Run(Hl7Source.FromString(Msh + end));
        Assert.Equal([Hl7MessageStatus.Succeeded, Hl7MessageStatus.Invalid], result.Messages.Select(m => m.Status));
        Assert.Throws<Hl7ParseException>(() => Hl7Parser.ParseMany(Msh + end));
    }

    [Theory]
    [InlineData("BHS|^~\\&|A")]
    [InlineData("BHS|^~\\&")]
    [InlineData("BTS|1")]
    [InlineData("BTS|")]
    [InlineData("FTS|1|some text")]
    public async Task A_message_joined_to_a_batch_segment_is_not_lost(string segment)
    {
        string text = Msh + segment + (Msh + Pid).Replace("M1", "M2", StringComparison.Ordinal);
        foreach (var source in (IHl7Source[])[Hl7Source.FromString(text), Hl7Source.FromStream(new MemoryStream(Encoding.UTF8.GetBytes(text)))])
            Assert.Equal(["M1", "M2"], (await Run(source)).SucceededMessages.Select(m => m.ControlId));
    }

    [Theory]
    [InlineData("BTS")]
    [InlineData("MSH")]
    public void A_name_after_the_line_break_of_a_word_processor_is_text(string name)
    {
        foreach (string end in (string[])["\r", "\n", "\v\r", "\x1C\r", "\vend\r"])
        {
            string text = $"{Msh}OBX|1|TX|N||According to the\v{name}{end}PV1|1|I\r";
            Assert.Equal(["MSH,OBX,PV1"], Hl7Parser.ParseMany(text).Select(m => string.Join(',', m.Segments.Select(s => s.Name))));
        }
    }

    [Theory]
    [InlineData("FHS|^~\\&|A\rBHS|^~\\&|A\rBTS|0\rFTS|1\r", null)]
    [InlineData("BHS|^~\\&|A\rBTS\r", null)]
    [InlineData("BHS|^~\\&|A\rBTS|2\r", "says the batch holds 2")]
    [InlineData("BHS|^~\\&|A\r", "batch file")] // cut off
    [InlineData("", "empty")]
    public async Task A_batch_without_messages_is_not_an_error(string text, string? error)
    {
        foreach (var source in (IHl7Source[])[Hl7Source.FromString(text), Hl7Source.FromStream(new MemoryStream(Encoding.UTF8.GetBytes(text))), Hl7Source.FromFile(Write("in", "a.hl7", text))])
        {
            var result = await Run(source);
            Assert.Equal(error is null ? 0 : 1, result.Messages.Count);
            if (error is not null) Assert.Contains(error, result.Messages[0].Error, StringComparison.Ordinal);
        }
        // What this library writes itself when there is nothing to put in the envelope.
        string path = Path.Combine(_dir.Path, "none.hl7");
        await Hl7FileWriter.WriteManyAsync([], path, envelope: new BatchEnvelopeOptions(), cancellationToken: Ct);
        Assert.Empty((await Run(Hl7Source.FromFile(path))).Messages);
    }

    [Fact]
    public void A_long_line_with_many_framing_characters_is_split_quickly()
    {
        // It starts like a trailer and turns out not to be one only at its end. Looking again at each framing character took minutes.
        string text = "BTS|1|" + new string('a', 400_000) + "|1|1|1|" + string.Concat(Enumerable.Repeat("\u000Bx", 200_000));
        var time = System.Diagnostics.Stopwatch.StartNew();
        Hl7BatchSplitter.Split(text, keepStrayText: true);
        Hl7Charset.Decode(Encoding.ASCII.GetBytes(text));
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(10), $"It took {time.Elapsed}.");
    }

    // ----- Fourth search: characters -----

    [Theory]
    [InlineData("UNICODE UTF-8", "M\\XC3\\\\XBC\\LLER", "MüLLER")]
    [InlineData("UNICODE UTF-8", "\\XE2\\\\X82AC\\5", "€5")]
    [InlineData("UNICODE UTF-8", "\\XF0\\\\X9F\\\\X98\\\\X80\\!", "😀!")]
    [InlineData("GB 18030-2000", "\\XC4\\\\XE3\\", "你")]
    [InlineData("8859/1", "\\XC3\\\\XBC\\", "Ã¼")] // two characters there
    [InlineData("UNICODE UTF-8", "\\X41\\\\X42\\", "AB")]
    [InlineData("UNICODE UTF-8", "A\\X\\BC", "A\\X\\BC")] // no bytes: it means nothing, and stays
    [InlineData("UNICODE UTF-8", "\\XC3\\\\XBC", "Ã\\XBC")] // the second one is not finished
    public void A_character_can_be_written_with_a_sequence_for_each_byte(string charset, string raw, string text)
    {
        var message = Hl7Message.Parse($"MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1||||||{charset}\rPID|1||12345||{raw}^PAT\r");
        Assert.Equal(text, message["PID-5-1"]);
        Assert.Contains(raw, message.ToString(), StringComparison.Ordinal);
        message["MSH-18"] = "UNICODE UTF-8";
        Assert.Equal(text, message["PID-5-1"]);
    }

    [Theory]
    [InlineData("MSH|A|B|C|D|20260101||ADT^A01|M2|P|2.5.1")]
    [InlineData("MSH|text")]
    [InlineData("MSH||")]
    public void A_header_without_delimiters_does_not_join_the_message_before_it(string header)
    {
        string first = "MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1\rPID|1||11||ONE^PAT\r";
        var parts = Hl7BatchSplitter.Split(first + header + "\rPID|1||22||TWO^PAT\r").ToList();
        Assert.Equal(2, parts.Count);
        Assert.Equal("11", Hl7Message.Parse(parts[0])["PID-3"]);
        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse(parts[1]));
    }

    [Theory]
    [InlineData("\\F\\XFC\\", "|XFC\\", "PAT")] // the first closing character belongs to \F\, so "XFC" is text there
    [InlineData("5\\6 \\XFC\\", "5\\6 \\XFC\\", "PAT")] // the same for a sequence that means nothing
    [InlineData("5\\6^\\XFC\\", "5\\6", "ü")] // a lone escape character is text, and ends with its component
    [InlineData("5\\^\\XFC\\", "5\\", "ü")]
    public void Only_whole_sequences_are_rewritten_for_another_character_set(string raw, string family, string given)
    {
        var message = Hl7Message.Parse($"MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1||||||8859/1\rPID|1||12345||{raw}^PAT\r");
        Assert.Equal((family, given), (message["PID-5-1"], message["PID-5-2"]));
        message["MSH-18"] = "UNICODE UTF-8";
        var again = Hl7Message.Parse(message.ToString());
        Assert.Equal((family, given), (again["PID-5-1"], again["PID-5-2"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("UNICODE UTF-8")]
    [InlineData("GB 18030-2000")]
    [InlineData("BIG-5")]
    public void Bytes_that_are_no_character_cost_no_exception_each(string charset)
    {
        // An exception for each of them made a file of 10 MB take a processor for more than ten seconds, each time it was read.
        string raw = string.Concat(Enumerable.Repeat("\\XFF\\", 200));
        var message = Hl7Message.Parse($"MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1||||||{charset}\rNTE|1||{raw}\r");
        int thread = Environment.CurrentManagedThreadId, thrown = 0;
        void Count(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            if (Environment.CurrentManagedThreadId == thread) thrown++;
        }
        AppDomain.CurrentDomain.FirstChanceException += Count;
        try
        {
            Assert.NotEmpty(message["NTE-3"]);
            message["MSH-18"] = "8859/1";
            Assert.NotEmpty(message.ToString());
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= Count;
        }
        Assert.Equal(0, thrown);
    }

    [Theory]
    [InlineData("日本")]
    [InlineData("ＵＴＦ－８")]
    [InlineData("é")]
    public void A_character_set_with_an_unreadable_name_is_unknown(string name)
    {
        Assert.Null(Hl7Charset.FromName(name));
        Assert.NotNull(Hl7Charset.FromName("UNICODE UTF-8"));
        Assert.NotNull(Hl7Charset.FromName(" -/ ")); // empty, as before
    }

    // ----- Fourth search: quarantine, anonymiser, clean-up -----

    [Fact]
    public async Task Every_handler_that_fails_is_reported()
    {
        // Only the last one was, so a failed database update could be hidden by another handler's error.
        var options = new Hl7ProcessingOptions();
        options.ResultHandlers.Add(new FailingHandler(new TimeoutException("first")));
        options.ResultHandlers.Add(new Recorder());
        options.ResultHandlers.Add(new FailingHandler(new FormatException("second")));
        var message = Assert.Single((await new Hl7Pipeline(options).RunAsync(Hl7Source.FromString(Msh), cancellationToken: Ct)).Messages);

        Assert.True(message.Succeeded);
        Assert.Equal("FailingHandler failed: TimeoutException; FailingHandler failed: FormatException", message.HandlerError);
        Assert.Equal(["first", "second"], Assert.IsType<AggregateException>(message.HandlerException).InnerExceptions.Select(e => e.Message));
    }

    private sealed class FailingHandler(Exception error) : IHl7ResultHandler
    {
        public ValueTask OnMessageCompletedAsync(Hl7MessageResult result, Hl7Message? message, CancellationToken cancellationToken) => throw error;
    }

    [Fact]
    public async Task The_quarantined_message_is_the_one_that_came_in_not_the_changed_one()
    {
        string folder = _dir.Sub("quarantine");
        var message = Hl7Message.Parse(Msh + Pid);
        var result = await Run(Hl7Source.FromMessages([message]), o =>
        {
            o.Validation.OnFailure = FailureAction.Quarantine;
            o.Validation.QuarantineDirectory = folder;
        }, m =>
        {
            m["PID-3"] = "CHANGED";
            m["MSH-9"] = "";
        });
        Assert.Equal((Hl7MessageStatus.Quarantined, Hl7ProcessingStage.ValidateAfter), (result.Messages[0].Status, result.Messages[0].Stage));
        Assert.Equal(Msh + Pid, File.ReadAllText(Assert.Single(_dir.Files("quarantine", "*.hl7"))));
    }

    [Fact]
    public async Task A_quarantined_message_with_the_wrong_character_set_can_be_read_again()
    {
        string folder = _dir.Sub("quarantine");
        // Read with a given encoding: a euro sign, which the character set in the header does not have. There is no message type either.
        string text = Msh.Replace("ADT^A01", "", StringComparison.Ordinal).Replace("|2.5.1", "|2.5.1||||||8859/1", StringComparison.Ordinal) + "PID|1||12345||PRICE€\r";
        var result = await Run(Hl7Source.FromStream(new MemoryStream(Encoding.UTF8.GetBytes(text)), encoding: Encoding.UTF8), o =>
        {
            o.Validation.OnFailure = FailureAction.Quarantine;
            o.Validation.QuarantineDirectory = folder;
        });
        Assert.Equal(Hl7MessageStatus.Quarantined, result.Messages[0].Status);
        var again = await Run(Hl7Source.FromFolder(folder));
        Assert.Equal("PRICE€", again.Messages[0].Message!["PID-5"]);
    }

    [Fact]
    public void A_header_that_ended_before_the_message_type_is_never_anonymised()
    {
        string[] header = Msh.TrimEnd('\r').Split('|');
        for (int fields = 1; fields < header.Length; fields++)
        {
            foreach (string end in (string[])["", "|", "||"])
            {
                string text = string.Join('|', header[..fields]) + end + "PID|1||Q7731^^^MRN||SMITHERS^JO||19800101|F\rPV1|1|I\r";
                string? result = null;
                try
                {
                    result = new Hl7Anonymizer().Anonymize(text);
                }
                catch (Hl7Exception)
                {
                    // Refused, as it should be.
                }
                Assert.False(result is not null && (result.Contains("Q7731", StringComparison.Ordinal) || result.Contains("SMITHERS", StringComparison.Ordinal)), text + " -> " + result);
            }
        }
    }

    [Fact]
    public void A_file_dated_in_the_future_is_reported_instead_of_kept_for_ever()
    {
        string wrong = Write("out", "wrong.hl7"), ahead = Write("out", "ahead.hl7"), old = Write("out", "old.hl7");
        File.SetLastWriteTimeUtc(wrong, DateTime.UtcNow.AddYears(20));
        File.SetLastWriteTimeUtc(ahead, DateTime.UtcNow.AddHours(2)); // a clock or a time zone that is slightly off
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-40));
        var report = new Hl7RetentionCleaner(new() { Directory = _dir.Sub("out"), MaxAge = TimeSpan.FromDays(30) }).Run(Ct);
        Assert.Equal(1, report.DeletedCount);
        Assert.Contains("future", Assert.Single(report.Items, f => f.Error is not null).Error, StringComparison.Ordinal);
        Assert.Equal([ahead, wrong], _dir.Files("out"));
    }

    // ----- Fourth search: transfers -----

    [Fact]
    public async Task A_file_that_is_finished_while_the_transfer_waits_for_it_is_moved()
    {
        string path = Write("in", "slow.hl7", string.Empty);
        Task<TransferReport> transfer;
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            writer.Write(Encoding.ASCII.GetBytes(Msh[..20]));
            writer.Flush();
            transfer = new Hl7FileTransfer(new() { Mode = TransferMode.Move, RetryCount = 20, RetryDelay = TimeSpan.FromMilliseconds(100) })
                .TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("out")], cancellationToken: Ct);
            await Task.Delay(300, Ct);
            writer.Write(Encoding.ASCII.GetBytes(Msh[20..]));
        }

        var result = Assert.Single((await transfer).Results);
        Assert.Equal((TransferStatus.Succeeded, null), (result.Status, result.Error));
        // It used to stay behind, so that each later run failed: the destination has a file with that name.
        Assert.False(File.Exists(path));
        Assert.Equal(Msh, await File.ReadAllTextAsync(Path.Combine(_dir.Path, "out", "slow.hl7"), Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_that_changes_after_a_destination_received_it_is_kept(bool sameLength)
    {
        string path = Write("in", "x.hl7");
        var transfer = new Hl7FileTransfer(new() { Mode = TransferMode.Move });
        using var second = new ChangingDestination(() => File.WriteAllText(path, sameLength ? Msh.Replace("M1", "M2", StringComparison.Ordinal) : Msh + "NTE|1\r"));
        using var first = new FileSystemDestination(_dir.Sub("out"));

        var results = (await transfer.TransferFilesAsync([path], [first, second], Ct)).Results;
        Assert.All(results, r => Assert.Contains("it changed while it was being copied", r.Error, StringComparison.Ordinal));
        Assert.True(File.Exists(path));
    }

    private sealed class ChangingDestination(Action change) : ITransferDestination
    {
        public string Name => "changing";

        public Task<TransferResult> SendAsync(string sourceFile, string relativeFolder, CancellationToken cancellationToken)
        {
            Thread.Sleep(20); // file dates are not finer than the system's clock tick
            change();
            return Task.FromResult(new TransferResult(sourceFile, Name, TransferStatus.Succeeded));
        }

        public void Dispose()
        {
        }
    }

    // ----- Fourth search: folders -----

    [Fact]
    public async Task A_pattern_with_a_sub_folder_also_searches_the_folders_below_it()
    {
        Write("in/new", "a.hl7");
        Write("in/new/deep/er", "b.hl7", Msh.Replace("M1", "M2", StringComparison.Ordinal));
        Write("in/other/new", "c.hl7");
        foreach (string pattern in (string[])["new/*.hl7", "new//*.hl7", "./new/*.hl7"])
        {
            Assert.Equal(["M1", "M2"], (await Run(Hl7Source.FromFolder(_dir.Sub("in"), pattern, recursive: true))).SucceededMessages.Select(m => m.ControlId));
            Assert.Equal(["M1"], (await Run(Hl7Source.FromFolder(_dir.Sub("in"), pattern))).SucceededMessages.Select(m => m.ControlId));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_destination_that_is_inside_the_source_through_a_link_is_not_sent_again(bool follow)
    {
        Write("in", "a.hl7");
        string done = _dir.Sub(Path.Combine("in", "done")), link = Path.Combine(_dir.Path, "delivered"), sourceLink = Path.Combine(_dir.Path, "source");
        if (!TryLinkFolder(link, done) || !TryLinkFolder(sourceLink, _dir.Sub("in"))) Assert.Skip("This account may not create links.");
        var transfer = new Hl7FileTransfer(new() { FollowSymbolicLinks = follow, OverwritePolicy = OverwritePolicy.Overwrite });
        foreach (var (from, to) in new[] { (_dir.Sub("in"), link), (sourceLink, done), (sourceLink, link), (_dir.Sub("in"), done) })
        {
            for (int i = 0; i < 2; i++)
                Assert.Single((await transfer.TransferFolderAsync(from, [to], recursive: true, cancellationToken: Ct)).Results);
        }
        Assert.Equal([Path.Combine(_dir.Path, "in", "a.hl7"), Path.Combine(done, "a.hl7")], _dir.Files("in"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Files_can_be_sent_to_a_folder_above_their_own(bool follow)
    {
        Write("top/in", "a.hl7");
        Write("top/in/sub", "b.hl7");
        var result = await new Hl7FileTransfer(new() { FollowSymbolicLinks = follow })
            .TransferFolderAsync(Path.Combine(_dir.Path, "top", "in"), [_dir.Sub("top")], recursive: true, cancellationToken: Ct);
        Assert.Equal(2, result.Results.Count);
        Assert.True(result.AllSucceeded);
        Assert.True(File.Exists(Path.Combine(_dir.Path, "top", "a.hl7")) && File.Exists(Path.Combine(_dir.Path, "top", "sub", "b.hl7")));
    }
}
