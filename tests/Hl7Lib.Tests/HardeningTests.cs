using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Hl7Lib.Audit;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Retention;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;
using Hl7Lib.Validation;

namespace Hl7Lib.Tests;

/// <summary>One or more tests for each finding of the December 2026 security review.</summary>
public sealed class HardeningTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private string Write(string folder, string name, string text = "content")
    {
        string path = Path.Combine(_dir.Sub(folder), name);
        File.WriteAllText(path, text);
        return path;
    }

    private static Hl7FileTransfer Mover(OverwritePolicy policy = OverwritePolicy.Rename) => new(new() { Mode = TransferMode.Move, OverwritePolicy = policy });

    // ----- Move -----

    [Fact]
    public async Task Move_keeps_the_source_when_the_destination_skipped_it()
    {
        string source = Write("in", "a.hl7", "new");
        Write("out", "a.hl7", "old");

        var results = await Mover(OverwritePolicy.Skip).TransferFilesAsync([source], [new TransferDestination(_dir.Sub("out"))], Ct);

        Assert.Equal(TransferStatus.Skipped, Assert.Single(results.Results).Status);
        Assert.Equal("new", await File.ReadAllTextAsync(source, Ct));
    }

    [Theory]
    [InlineData(OverwritePolicy.Overwrite)]
    [InlineData(OverwritePolicy.Rename)]
    [InlineData(OverwritePolicy.Skip)]
    public async Task Move_into_the_same_folder_never_loses_the_file(OverwritePolicy policy)
    {
        string source = Write("in", "a.hl7");
        var destinations = new List<string> { _dir.Sub("in") };
        if (!OperatingSystem.IsWindows())
        {
            // The same folder under another name.
            Directory.CreateSymbolicLink(Path.Combine(_dir.Path, "alias"), _dir.Sub("in"));
            destinations.Add(Path.Combine(_dir.Path, "alias"));
        }

        foreach (string destination in destinations)
        {
            await Mover(policy).TransferFilesAsync([source], [new TransferDestination(destination)], Ct);
            Assert.Equal([source], _dir.Files("in"));
        }
    }

    [Fact]
    public async Task Move_with_overwrite_keeps_files_that_share_a_name()
    {
        string one = Write("in1", "a.hl7", "one"), two = Write("in2", "a.hl7", "two");

        var results = await Mover(OverwritePolicy.Overwrite).TransferFilesAsync([one, two], [new TransferDestination(_dir.Sub("out"))], Ct);

        Assert.Equal([TransferStatus.Succeeded, TransferStatus.Failed], results.Results.Select(r => r.Status));
        Assert.False(File.Exists(one));
        Assert.Equal("two", await File.ReadAllTextAsync(two, Ct));
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(_dir.Path, "out", "a.hl7"), Ct));
    }

    [Fact]
    public async Task Transfer_refuses_an_empty_destination_list()
    {
        string source = Write("in", "a.hl7");
        await Assert.ThrowsAsync<ArgumentException>(() => Mover().TransferFilesAsync([source], Array.Empty<ITransferDestination>(), Ct));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task A_custom_destination_that_throws_fails_only_that_file()
    {
        string source = Write("in", "a.hl7");
        var results = await Mover().TransferFilesAsync([source], [new ThrowingDestination()], Ct);
        Assert.Equal(TransferStatus.Failed, Assert.Single(results.Results).Status);
        Assert.True(File.Exists(source));
    }

    private sealed class ThrowingDestination : ITransferDestination
    {
        public string Name => "custom";
        public Task<TransferResult> SendAsync(string sourceFile, string relativeFolder, CancellationToken cancellationToken) => throw new TaskCanceledException("timeout");
        public void Dispose() { }
    }

    // ----- Single file -----

    private sealed class Handler(Func<Hl7MessageResult, Task> action) : IHl7ResultHandler
    {
        public ValueTask OnMessageCompletedAsync(Hl7MessageResult result, Hl7Message? message, CancellationToken cancellationToken) => new(action(result));
    }

    private Hl7ProcessingOptions SingleFile(List<(Hl7MessageStatus Status, bool FileExists)> seen)
    {
        var options = new Hl7ProcessingOptions { Output = new() { Mode = OutputMode.SingleFile, Directory = _dir.Sub("out"), SingleFileName = "all.hl7" } };
        options.ResultHandlers.Add(new Handler(r =>
        {
            lock (seen) seen.Add((r.Status, File.Exists(Path.Combine(_dir.Path, "out", "all.hl7"))));
            return Task.CompletedTask;
        }));
        return options;
    }

    [Fact]
    public async Task Single_file_messages_are_reported_only_once_the_file_exists()
    {
        var seen = new List<(Hl7MessageStatus Status, bool FileExists)>();
        var result = await new Hl7Pipeline(SingleFile(seen)).RunAsync(Hl7Source.FromStrings(Enumerable.Range(1, 20).Select(i => TestData.Adt(i))), cancellationToken: Ct);

        Assert.Equal(20, result.SucceededCount);
        Assert.Equal(20, seen.Count);
        Assert.All(seen, s => Assert.Equal((Hl7MessageStatus.Succeeded, true), s));
        Assert.All(result.Messages, m => Assert.Equal(result.SingleFile, m.OutputFile));
    }

    [Fact]
    public async Task Single_file_messages_fail_when_the_run_stops_before_the_file_is_written()
    {
        var seen = new List<(Hl7MessageStatus Status, bool FileExists)>();
        var options = SingleFile(seen);
        options.ContinueOnError = false;
        options.MaxDegreeOfParallelism = 1;
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.Adt(1), TestData.Adt(2), "not hl7"]), cancellationToken: Ct);

        Assert.Equal(0, result.SucceededCount);
        Assert.Equal(3, seen.Count);
        Assert.DoesNotContain(seen, s => s.Status == Hl7MessageStatus.Succeeded);
        Assert.Empty(_dir.Files("out"));
    }

    [Fact]
    public async Task Single_file_messages_are_reported_as_failed_when_the_run_is_cancelled()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new List<(Hl7MessageStatus Status, bool FileExists)>();
        var options = SingleFile(seen);
        options.MaxDegreeOfParallelism = 1;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Hl7Pipeline(options).RunAsync(
            Hl7Source.FromStrings(Enumerable.Range(1, 100).Select(i => TestData.Adt(i))), m => { if (m.ControlId == "MSG00010") cts.Cancel(); }, cts.Token));

        Assert.True(seen.Count >= 9);
        Assert.All(seen, s => Assert.Equal((Hl7MessageStatus.Failed, false), s));
        Assert.Empty(_dir.Files("out"));
    }

    [Fact]
    public async Task Single_file_messages_are_skipped_when_the_file_already_exists()
    {
        Write("out", "all.hl7", "old");
        var seen = new List<(Hl7MessageStatus Status, bool FileExists)>();
        var options = SingleFile(seen);
        options.Output.File.OverwritePolicy = OverwritePolicy.Skip;
        await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.Adt(1)]), cancellationToken: Ct);

        Assert.Equal(Hl7MessageStatus.Skipped, Assert.Single(seen).Status);
    }

    [Fact]
    public async Task Single_file_messages_fail_when_the_transfer_fails()
    {
        var seen = new List<(Hl7MessageStatus Status, bool FileExists)>();
        var options = SingleFile(seen);
        options.Transfer.Destinations.Add(new TransferDestination(Path.Combine(Write("blocker", "file"), "sub"))); // a folder cannot be made inside a file
        options.Transfer.RetryCount = 0;
        await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.Adt(1)]), cancellationToken: Ct);

        Assert.Equal(Hl7MessageStatus.Failed, Assert.Single(seen).Status);
    }

    // ----- Cancellation, timeouts, stopping -----

    [Fact]
    public async Task A_timeout_in_user_code_fails_one_message_not_the_run()
    {
        int calls = 0;
        var options = new Hl7ProcessingOptions { Output = new() { Mode = OutputMode.None } };
        options.ResultHandlers.Add(new Handler(r => r.Index == 5 ? throw new TaskCanceledException("sql timeout") : Task.CompletedTask));
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings(Enumerable.Range(1, 20).Select(i => TestData.Adt(i))),
            _ => { if (Interlocked.Increment(ref calls) == 3) throw new TaskCanceledException("http timeout"); }, Ct);

        Assert.Equal(20, result.Messages.Count);
        Assert.Equal(1, result.FailedCount);
        Assert.NotNull(result.Messages[5].HandlerError);
    }

    [Fact]
    public async Task A_cancelled_run_still_ends_in_the_audit_trail_with_every_written_file_recorded()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var sink = new ListSink();
        int handled = 0;
        var options = new Hl7ProcessingOptions { Audit = sink, MaxDegreeOfParallelism = 4, Output = new() { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out") } };
        options.ResultHandlers.Add(new Handler(_ => { Interlocked.Increment(ref handled); return Task.CompletedTask; }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Hl7Pipeline(options).RunAsync(
            Hl7Source.FromStrings(Enumerable.Range(1, 500).Select(i => TestData.Adt(i))), m => { if (m.ControlId == "MSG00050") cts.Cancel(); }, cts.Token));

        Assert.Equal("Cancelled", sink.Events.Single(e => e.Type == Hl7AuditEventType.RunCompleted).Outcome);
        Assert.True(handled >= _dir.Files("out").Length, "every written file was reported to the handler");
    }

    private sealed class ListSink : IHl7AuditSink
    {
        public List<Hl7AuditEvent> Events { get; } = [];
        public void Write(Hl7AuditEvent auditEvent) { lock (Events) Events.Add(auditEvent); }
    }

    [Fact]
    public async Task Stopping_reports_and_delivers_every_message_already_written()
    {
        int handled = 0;
        var options = new Hl7ProcessingOptions
        {
            ContinueOnError = false,
            MaxDegreeOfParallelism = 8,
            Output = new() { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out") },
            Transfer = new() { Destinations = { new TransferDestination(_dir.Sub("dest")) } },
        };
        options.ResultHandlers.Add(new Handler(r => { if (r.Succeeded) Interlocked.Increment(ref handled); return Task.CompletedTask; }));
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings(Enumerable.Range(1, 500).Select(i => TestData.Adt(i))),
            m => { if (m.ControlId == "MSG00050") throw new InvalidOperationException(); }, Ct);

        Assert.NotNull(result.StopReason);
        int written = _dir.Files("out").Length;
        Assert.True(written < 499);
        Assert.Equal((written, written, written), (_dir.Files("dest").Length, handled, result.SucceededCount));
    }

    // ----- Naming -----

    [Theory]
    [InlineData(OverwritePolicy.Overwrite)]
    [InlineData(OverwritePolicy.Rename)]
    [InlineData(OverwritePolicy.Skip)]
    public async Task Repeated_ids_never_take_the_name_of_a_later_message(OverwritePolicy policy)
    {
        static string WithId(string id) => $"MSH|^~\\&|A|B|C|D|2026||ADT^A01|{id}|P|2.5.1\rPID|1||{id}\r";
        var options = new Hl7ProcessingOptions { MaxDegreeOfParallelism = 1, Output = new() { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out"), File = new() { OverwritePolicy = policy } } };
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([WithId("A"), WithId("A"), WithId("A_2"), WithId("A_1")]), cancellationToken: Ct);

        Assert.True(result.SucceededCount == 4, string.Join("; ", result.Messages.Select(m => m.Error)));
        Assert.Equal(4, _dir.Files("out").Length);
    }

    [Fact]
    public async Task A_naming_callback_that_throws_fails_only_its_message_and_hides_the_text()
    {
        var options = new Hl7ProcessingOptions { Output = new() { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out") } };
        options.Output.FileNaming = FileNamingStrategy.Custom((m, _, _) => m.ControlId == "MSG00002" ? throw new InvalidOperationException("DOE") : m.ControlId);
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.Adt(1), TestData.Adt(2), TestData.Adt(3)]), cancellationToken: Ct);

        Assert.Equal((2, 1), (result.SucceededCount, result.FailedCount));
        Assert.DoesNotContain("DOE", result.Messages[1].Error);
    }

    [Fact]
    public async Task Long_non_latin_ids_give_a_usable_file_name()
    {
        var options = new Hl7ProcessingOptions { Output = new() { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out") } };
        string message = TestData.Adt(1).Replace("MSG00001", string.Concat(Enumerable.Repeat("病\U00020000", 100)));
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([message, message]), cancellationToken: Ct);
        Assert.Equal(2, result.SucceededCount);
    }

    // ----- Validation -----

    [Fact]
    public async Task Setting_a_rule_set_is_enough_to_use_it()
    {
        var rules = new Hl7RuleSet().ForMessageType("ADT").RequireSegment("ZZZ");
        Hl7RuleSet set = rules;
        var options = new Hl7ProcessingOptions { Validation = new() { RuleSet = set }, Output = new() { Mode = OutputMode.None } };
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.Adt(1)]), cancellationToken: Ct);
        Assert.Equal(1, result.InvalidCount);

        options.Validation = new() { RuleSet = set, Level = ValidationLevel.Structural };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.Adt(1)]), cancellationToken: Ct));
    }

    private static bool Valid(Action<MessageTypeRules> rule, string pid)
    {
        var rules = new Hl7RuleSet { IncludeStructuralChecks = false };
        rule(rules.ForAllMessages());
        return rules.Validate(Hl7Message.Parse($"MSH|^~\\&|A|B|C|D|2026||ADT^A01|1|P|2.5.1\r{pid}\r")).IsValid;
    }

    [Theory]
    [InlineData("PID|1||^^^", false)]
    [InlineData("PID|1||\"\"", false)]
    [InlineData("PID|1||  ", false)]
    [InlineData("PV1|1", false)]              // the segment is missing altogether
    [InlineData("PID|1||~123", true)]         // present in the second repetition
    [InlineData("PID|1||123", true)]
    public void Required_fields_need_real_content(string pid, bool valid)
    {
        Assert.Equal(valid, Valid(r => r.RequireField("PID-3-1"), pid));
        Assert.Equal(valid, Valid(r => r.RequireField("PID-3"), pid));
    }

    [Fact]
    public void Value_rules_check_every_repetition_and_the_whole_value()
    {
        Assert.True(Valid(r => r.RequireField("OBX-11", onlyIfSegmentPresent: true), "PID|1"));
        Assert.False(Valid(r => r.Matches("PID-3-1", "^[0-9]+$"), "PID|1||123~BAD"));
        Assert.True(Valid(r => r.Matches("PID-3-1", "^[0-9]+$"), "PID|1||123~456"));
        Assert.False(Valid(r => r.Matches("PID-3-1", "^[0-9]+$"), "PID|1||123\\X0A\\"));
    }

    [Theory]
    [InlineData("\"\"", true)]      // "delete the value you have" is valid in every field
    [InlineData("", true)]
    [InlineData("\"\"x", false)]
    public void Value_rules_accept_the_delete_marker(string value, bool valid)
    {
        string pid = $"PID|1||{value}||||{value}|{value}";
        Assert.Equal(valid, Valid(r => r.IsDateTime("PID-7"), pid));
        Assert.Equal(valid, Valid(r => r.AllowedValues("PID-8", "M", "F"), pid));
        Assert.Equal(valid, Valid(r => r.Matches("PID-3-1", "^[0-9]+$"), pid));
    }

    [Theory]
    [InlineData("20260101\n")]
    [InlineData("\u0662\u0660\u0662\u0666")]
    public void Dates_must_be_plain_digits(string value) => Assert.False(Hl7DateTime.IsValid(value));

    [Fact]
    public void Header_fields_need_real_content()
    {
        var result = StructuralValidator.Instance.Validate(Hl7Message.Parse("MSH|^~\\&|A|B|C|D|2026||\"\"|\"\"|\"\"|\"\"\r"));
        Assert.True(result.Issues.Count(i => i.Severity == ValidationSeverity.Error) >= 4);
    }

    // ----- Parsing and editing -----

    [Fact]
    public void Tiny_hostile_messages_do_not_use_huge_amounts_of_memory()
    {
        // Almost the most delimiters allowed, in MSH-9: reading the type once built an object for each one (about 190 times the size).
        string message = "MSH|^~\\&|A|B|C|D|2026||" + new string('^', 900_000) + "|1|P|2.5.1\r";
        long before = GC.GetAllocatedBytesForCurrentThread();
        var parsed = Hl7Message.Parse(message);
        StructuralValidator.Instance.Validate(parsed);
        long used = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(used < 25_000_000, $"{used:N0} bytes");

        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse("MSH|^~\\&|A|B|C|D|2026||" + new string('^', Hl7Parser.MaxDelimiters + 1)));
        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse("MSH|^~\\&|A\r" + string.Concat(Enumerable.Repeat("NTE\r", 100_000))));
        Assert.Throws<Hl7ParseException>(() => Hl7Parser.ParseMany(string.Concat(Enumerable.Repeat("MSH|^~\\&\r", 250_001))));
    }

    [Fact]
    public void Raw_values_cannot_inject_segments_or_fields()
    {
        var pid = Hl7Message.Parse(TestData.AdtA01).GetSegment("PID")!;
        Assert.Throws<Hl7PathException>(() => pid.Field(5).Raw = "A\rZZZ|1");
        Assert.Throws<Hl7PathException>(() => pid.Field(5).Raw = "A|B");
        Assert.Throws<Hl7PathException>(() => pid.Field(5).Repetition(1).Raw = "A~B");
        Assert.Throws<Hl7PathException>(() => pid.Field(5).Repetition(1).Component(1).Raw = "A^B");
        Assert.Throws<Hl7PathException>(() => pid.Field(5).Repetition(1).Component(1).Raw = "A\nB");
        pid.Field(5).Repetition(1).Component(1).Raw = "A&B";
        Assert.Equal("A&B^JANE^Q", pid.Field(5).Raw);
    }

    [Theory]
    [InlineData("FHS")]
    [InlineData("BHS")]
    [InlineData("BTS")]
    [InlineData("FTS")]
    public void Batch_segments_cannot_be_inside_a_message(string name)
    {
        Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse(TestData.AdtA01 + name + "|1\r"));
        Assert.Throws<InvalidOperationException>(() => Hl7Message.Parse(TestData.AdtA01).AddSegment(name));
    }

    [Fact]
    public void Parse_errors_do_not_quote_the_text()
    {
        var ex = Assert.Throws<Hl7ParseException>(() => Hl7Message.Parse("MSH|^~\\&|A\rDOE, JANE\r"));
        Assert.DoesNotContain("DOE", ex.Message);
    }

    // ----- Files and folders -----

    [Fact]
    public async Task Two_audit_sinks_in_one_folder_never_corrupt_each_other()
    {
        string folder = _dir.Sub("audit");
        using (var a = new JsonLinesAuditSink(folder))
        using (var b = new JsonLinesAuditSink(folder))
        {
            await Task.WhenAll(new[] { a, b }.Select(sink => Task.Run(() =>
            {
                for (int i = 0; i < 200; i++) sink.Write(new Hl7AuditEvent { Type = Hl7AuditEventType.RunStarted, Detail = $"event {i}" });
            }, Ct)));
        }

        Assert.Equal(2, _dir.Files("audit", "audit-*.jsonl").Length);
        var lines = _dir.Files("audit").SelectMany(File.ReadAllLines).ToList();
        Assert.Equal(400, lines.Count);
        Assert.All(lines, l => Assert.Equal(JsonValueKind.Object, JsonElement.Parse(l).ValueKind));
    }

    [Theory]
    [InlineData("**")]
    [InlineData("?*")]
    [InlineData("*.?*")]
    [InlineData("*.*l")]
    public async Task Retention_refuses_patterns_that_match_almost_anything(string pattern)
    {
        string file = Write("in", "a.hl7");
        var options = new RetentionOptions { Directory = _dir.Sub("in"), MaxAge = TimeSpan.FromDays(1), Patterns = { pattern } };
        await Assert.ThrowsAsync<ArgumentException>(() => Task.Run(() => new Hl7RetentionCleaner(options), Ct));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Copies_are_dated_when_they_arrive()
    {
        string source = Write("in", "a.hl7");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddYears(-3));
        await new Hl7FileTransfer().TransferFilesAsync([source], [new TransferDestination(_dir.Sub("out"))], Ct);
        Assert.True(File.GetLastWriteTimeUtc(_dir.Files("out").Single()) > DateTime.UtcNow.AddHours(-1));
    }

    [Fact]
    public async Task Links_and_pipes_found_in_a_folder_are_not_read()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating links needs administrator rights on Windows.");
        string secret = Write("private", "secret.hl7", TestData.AdtA01);
        string link = Path.Combine(_dir.Sub("in"), "a.hl7"), pipe = Path.Combine(_dir.Sub("in"), "b.hl7");
        File.CreateSymbolicLink(link, secret);
        using (var p = Process.Start("mkfifo", [pipe])) await p.WaitForExitAsync(Ct);

        // Straight to the opening step: this is what happens when the file is swapped after the folder was listed.
        Assert.Throws<IOException>(() => SafeRead.Open(link, _dir.Sub("in")));
        await Assert.ThrowsAsync<IOException>(() => Task.Run(() => SafeRead.Open(pipe, _dir.Sub("in")), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await Assert.ThrowsAsync<IOException>(() => Task.Run(() => SafeRead.Open(pipe), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        // A folder below the root swapped for a link.
        Directory.CreateSymbolicLink(Path.Combine(_dir.Sub("in"), "sub"), _dir.Sub("private"));
        Assert.Throws<IOException>(() => SafeRead.Open(Path.Combine(_dir.Path, "in", "sub", "secret.hl7"), _dir.Sub("in")));

        // A file you name yourself may be a link.
        using var stream = SafeRead.Open(link);
        Assert.True(stream.Length > 0);
    }

    [Fact]
    public async Task Every_folder_created_is_private()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix permissions.");
            return;
        }
        var options = new Hl7ProcessingOptions { Output = new() { Mode = OutputMode.FilePerMessage, Directory = Path.Combine(_dir.Path, "a", "b", "c") } };
        await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.Adt(1)]), cancellationToken: Ct);

        foreach (string folder in new[] { "a", "a/b", "a/b/c" })
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(Path.Combine(_dir.Path, folder)) & (UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute));
    }

    [Fact]
    public void Network_passwords_cannot_be_written_out()
    {
        var credential = new NetworkShareCredential("DOMAIN\\svc", "pa55word");
        Assert.DoesNotContain("pa55word", JsonSerializer.Serialize(credential) + credential);
        Assert.DoesNotContain(typeof(NetworkShareCredential).GetProperties(), p => p.Name == "Password");
    }

    // ----- Follow-up review: rules -----

    [Theory]
    [InlineData("ADT^A01", "ADT^A01")]
    [InlineData("ADT^A01^ADT_A01", "ADT^A01^ADT_A01")]
    [InlineData("ADT^A01^ADT_A01", "ADT^A01")]
    [InlineData("adt^a01", "ADT^A01")]
    [InlineData("ADT^A01", "adt^a01")]
    [InlineData("ADT^A01", "ADT ^ A01 ")]
    [InlineData("ADT^*", "ADT^A01")]
    [InlineData(" ADT ^ A01 ", "ADT^A01")]
    [InlineData("*^A01", "ADT^A01")]
    [InlineData("*", "ADT^A01")]
    public void Rules_run_however_the_message_type_is_written(string ruleType, string messageType)
    {
        Hl7RuleSet rules = new Hl7RuleSet().ForMessageType(ruleType).RequireField("PID-3");
        Assert.False(rules.Validate(Hl7Message.Parse($"MSH|^~\\&|A|B|C|D|2026||{messageType}|1|P|2.5.1\rPID|1\r")).IsValid);
        Assert.True(rules.Validate(Hl7Message.Parse("MSH|^~\\&|A|B|C|D|2026||ORU^R02|1|P|2.5.1\rPID|1\r")).IsValid || ruleType == "*");
    }

    [Theory]
    [InlineData("ADT_A01")]
    [InlineData("ADT^")]
    [InlineData("^A01")]
    [InlineData("ADT^A01^ADT_A01^X")]
    [InlineData("ADT|A01")]
    public void Rules_that_could_never_run_are_refused(string ruleType) =>
        Assert.Throws<ArgumentException>(() => new Hl7RuleSet().ForMessageType(ruleType));

    private sealed class RejectsEverything : IHl7Validator
    {
        public ValidationResult Validate(Hl7Message message) => new([new(ValidationSeverity.Error, "message", "MINE", "No.")]);
    }

    [Fact]
    public async Task A_custom_validator_and_a_rule_set_both_run()
    {
        var options = new Hl7ProcessingOptions();
        options.Validation.Validator = new RejectsEverything();
        options.Validation.RuleSet = new Hl7RuleSet().ForAllMessages().RequireField("PID-30");

        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromString(TestData.Adt(1)), Ct);

        Assert.Equal(["MINE", "REQUIRED"], Assert.Single(result.Messages).Validation!.Issues.Select(i => i.Code));
    }

    // ----- Follow-up review: delivery -----

    [Theory]
    [InlineData(OutputMode.FilePerMessage)]
    [InlineData(OutputMode.SingleFile)]
    public async Task A_message_the_destination_skipped_is_not_reported_as_succeeded(OutputMode mode)
    {
        string existing = Write("dest", mode == OutputMode.SingleFile ? "all.hl7" : "MSG00001.hl7", "older");
        var seen = new List<Hl7MessageStatus>();
        var options = new Hl7ProcessingOptions { Output = new() { Mode = mode, Directory = _dir.Sub("out"), SingleFileName = "all.hl7" } };
        options.Transfer.Destinations.Add(_dir.Sub("dest"));
        options.Transfer.Destinations.Add(_dir.Sub("other"));
        options.Transfer.OverwritePolicy = OverwritePolicy.Skip;
        options.ResultHandlers.Add(new Handler(r => { lock (seen) seen.Add(r.Status); return Task.CompletedTask; }));

        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromString(TestData.Adt(1)), Ct);

        var message = Assert.Single(result.Messages);
        Assert.Equal((Hl7MessageStatus.Skipped, Hl7ProcessingStage.Transfer), (message.Status, message.Stage));
        Assert.Contains("already exists", message.Error);
        Assert.Equal([Hl7MessageStatus.Skipped], seen);
        Assert.Equal("older", await File.ReadAllTextAsync(existing, Ct));
    }

    // ----- Follow-up review: audit log -----

    private static readonly Hl7AuditEvent AnEvent = new() { Type = Hl7AuditEventType.RunStarted };

    [Fact]
    public void An_audit_file_that_cannot_be_opened_does_not_lose_events()
    {
        // A folder with the file's name gives the same error as a file owned by another account.
        Directory.CreateDirectory(Path.Combine(_dir.Path, $"audit-{AnEvent.Timestamp.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.jsonl"));

        using (var sink = new JsonLinesAuditSink(_dir.Path)) sink.Write(AnEvent);

        Assert.Single(File.ReadAllLines(Assert.Single(_dir.Files(pattern: "audit-*_2.jsonl"))));
    }

    [Fact]
    public void A_line_cut_short_by_a_crash_does_not_spoil_the_next()
    {
        using (var sink = new JsonLinesAuditSink(_dir.Path)) sink.Write(AnEvent);
        string file = Assert.Single(_dir.Files());
        File.AppendAllText(file, "{\"timestamp\":\"20");

        for (int i = 0; i < 2; i++)
        {
            using var sink = new JsonLinesAuditSink(_dir.Path);
            sink.Write(AnEvent);
        }

        string[] lines = File.ReadAllLines(file);
        Assert.Equal(4, lines.Length);
        foreach (int i in (int[])[0, 2, 3]) JsonDocument.Parse(lines[i]).Dispose();
    }

    // ----- Follow-up review: memory -----

    [Fact]
    public async Task Single_file_runs_do_not_keep_messages_in_memory_for_handlers_or_audit()
    {
        const int count = 300;
        var alive = new List<WeakReference>();
        int stillAlive = -1;
        var ids = new List<string>();
        var audit = new ListSink();
        var options = new Hl7ProcessingOptions
        {
            RetainMessages = false,
            Audit = audit,
            MaxDegreeOfParallelism = 4,
            Output = new() { Mode = OutputMode.SingleFile, Directory = _dir.Sub("out") },
        };
        options.ResultHandlers.Add(new MessageHandler(m => { lock (ids) ids.Add($"{m!.ControlId}:{m["PID-5"]}"); }));

        IEnumerable<string> Messages()
        {
            for (int i = 1; i <= count; i++) yield return TestData.Adt(i);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            lock (alive) stillAlive = alive.Count(a => a.IsAlive);
        }

        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings(Messages()),
            m => { m["PID-5"] = "ZOË王"; lock (alive) alive.Add(new WeakReference(m)); }, Ct);

        Assert.Equal(count, result.SucceededCount);
        Assert.InRange(stillAlive, 0, 50);
        Assert.Equal(Enumerable.Range(1, count).Select(i => $"MSG{i:D5}:ZOË王"), ids.Order());
        Assert.Equal(count, audit.Events.Count(e => e is { Type: Hl7AuditEventType.MessageProcessed, ControlId.Length: 8, MessageType: "ADT^A01" }));
        Assert.Equal([result.SingleFile], _dir.Files("out")); // no temporary file left
    }

    private sealed class MessageHandler(Action<Hl7Message?> action) : IHl7ResultHandler
    {
        public ValueTask OnMessageCompletedAsync(Hl7MessageResult result, Hl7Message? message, CancellationToken cancellationToken)
        {
            action(message);
            return ValueTask.CompletedTask;
        }
    }
}
