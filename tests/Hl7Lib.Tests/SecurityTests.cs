using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;
using Hl7Lib.Validation;

namespace Hl7Lib.Tests;

/// <summary>Regression tests for the security review findings.</summary>
public sealed class SecurityTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Adt(int n, string controlId) =>
        $"MSH|^~\\&|A|B|C|D|20261217||ADT^A01|{controlId}|P|2.5.1\rPID|1||{n}||DOE^JANE\rPV1|1|I\r";

    private const UnixFileMode Mode0640 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
    private const UnixFileMode Mode0750 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;

    // ----- Finding 1: patient data readable by every local account (Linux) ------------------------

    [Fact]
    public async Task Written_files_and_new_folders_are_not_readable_by_other_users()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses folder ACLs instead of file modes.");
        string? file = await Hl7FileWriter.WriteAsync(Hl7Message.Parse(Adt(1, "X")), Path.Combine(_dir.Path, "new", "x.hl7"), cancellationToken: Ct);

        Assert.Equal(Mode0640, ModeOf(file!));
        Assert.Equal(Mode0750, ModeOf(Path.Combine(_dir.Path, "new")));
    }

    [Fact]
    public async Task Pipeline_batch_quarantine_and_transfer_files_use_restricted_modes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses folder ACLs instead of file modes.");
        var options = new Hl7ProcessingOptions
        {
            Validation = new() { OnFailure = FailureAction.Quarantine, QuarantineDirectory = Path.Combine(_dir.Path, "q") },
            Output = new() { Mode = OutputMode.SingleFile, Directory = Path.Combine(_dir.Path, "out"), UseBatchEnvelope = true },
        };
        options.Transfer.Destinations.Add(Path.Combine(_dir.Path, "dest"));

        await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([Adt(1, "A"), "not hl7"]), Ct);

        string[] files = _dir.Files();
        Assert.Equal(4, files.Length); // batch file, its copy, quarantined message and its report
        Assert.All(files, f => Assert.Equal(Mode0640, ModeOf(f)));
    }

    [Fact]
    public async Task Operating_system_default_permissions_can_be_chosen()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows uses folder ACLs instead of file modes.");
        string? file = await Hl7FileWriter.WriteAsync(Hl7Message.Parse(Adt(1, "X")), Path.Combine(_dir.Path, "x.hl7"),
            new Hl7FileWriteOptions { Permissions = FilePermissions.OperatingSystemDefault }, Ct);

        Assert.True(ModeOf(file!).HasFlag(UnixFileMode.UserRead));
    }

    // ----- Finding 2: one bad message or rule aborting the whole run -----------------------------------

    [Fact]
    public async Task A_rule_that_throws_fails_only_that_message()
    {
        var rules = new Hl7RuleSet().ForAllMessages()
            .Custom("PID", m => m["PID-3"] == "2" ? throw new InvalidOperationException("boom DOE") : null);
        var pipeline = new Hl7Pipeline(new() { MaxDegreeOfParallelism = 2, Validation = new() { Level = ValidationLevel.Rules, RuleSet = rules } });

        var result = await pipeline.RunAsync(Hl7Source.FromStrings(Enumerable.Range(1, 5).Select(i => Adt(i, $"M{i}"))), Ct);

        Assert.Equal(4, result.SucceededCount);
        var bad = Assert.Single(result.Messages, m => !m.Succeeded);
        Assert.Equal(Hl7MessageStatus.Invalid, bad.Status);
        var issue = Assert.Single(bad.Validation!.Issues);
        Assert.Equal("RULE_ERROR", issue.Code);
        Assert.DoesNotContain("DOE", issue.Description);
    }

    [Fact]
    public async Task A_custom_validator_that_throws_fails_only_that_message()
    {
        var pipeline = new Hl7Pipeline(new() { Validation = new() { Validator = new ThrowingValidator() } });
        var result = await pipeline.RunAsync(Hl7Source.FromStrings([Adt(1, "A"), Adt(2, "B")]), Ct);

        Assert.Equal(2, result.InvalidCount);
        Assert.All(result.Messages, m => Assert.Equal("VALIDATOR_ERROR", m.Validation!.Issues[0].Code));
    }

    [Fact]
    public void A_pattern_that_times_out_is_reported_not_thrown()
    {
        // Catastrophic backtracking: (a+)+$ against "aaaa...!" runs far longer than the 1-second limit. The look-ahead rules
        // out the engine that does not have this problem.
        var m = Hl7Message.Parse(Adt(1, "X"));
        m["PID-5-1"] = new string('a', 5000) + "!";
        var rules = new Hl7RuleSet { IncludeStructuralChecks = false }.ForAllMessages().Matches("PID-5-1", "^(?=(a+)+$)");

        var result = rules.Validate(m);

        Assert.Equal("PATTERN_TIMEOUT", Assert.Single(result.Issues).Code);
    }

    [Fact]
    public async Task Unreadable_and_oversized_files_fail_individually()
    {
        string input = _dir.Sub("in");
        await File.WriteAllTextAsync(Path.Combine(input, "a.hl7"), Adt(1, "A"), Ct);
        await File.WriteAllTextAsync(Path.Combine(input, "b.hl7"), Adt(2, "B") + new string('x', 2000), Ct);
        await File.WriteAllTextAsync(Path.Combine(input, "c.hl7"), Adt(3, "C"), Ct);

        var result = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(input, maxFileBytes: 1000), Ct);

        Assert.Equal(["a.hl7", "b.hl7", "c.hl7"], result.Messages.Select(m => m.SourceId));
        Assert.Equal(2, result.SucceededCount);
        var big = result.Messages[1];
        Assert.Equal(Hl7MessageStatus.Invalid, big.Status);
        Assert.Equal("READ", big.Validation!.Issues[0].Code);
        Assert.Contains("limit", big.Error);
    }

    [Fact]
    public async Task Oversized_streams_are_not_read_into_memory()
    {
        using var stream = new MemoryStream(new byte[5000]);
        var items = await Hl7Source.FromStream(stream, maxBytes: 1000).ReadAsync(Ct).ToListAsync(Ct);

        var item = Assert.Single(items);
        Assert.Null(item.RawText);
        Assert.NotNull(item.ReadError);
    }

    [Fact]
    public async Task Unreadable_items_are_quarantined_as_a_report_only()
    {
        string input = _dir.Sub("in");
        await File.WriteAllTextAsync(Path.Combine(input, "big.hl7"), new string('x', 2000), Ct);
        var pipeline = new Hl7Pipeline(new() { Validation = new() { OnFailure = FailureAction.Quarantine, QuarantineDirectory = Path.Combine(_dir.Path, "q") } });

        var result = await pipeline.RunAsync(Hl7Source.FromFolder(input, maxFileBytes: 1000), Ct);

        Assert.Equal(Hl7MessageStatus.Quarantined, result.Messages[0].Status);
        Assert.Equal(["big.errors.txt"], _dir.Files("q").Select(Path.GetFileName));
    }

    // ----- Finding 3: unbounded memory while a single-file run waits on a slow message -----------------

    [Fact]
    public async Task Single_file_mode_does_not_run_far_ahead_of_a_stalled_message()
    {
        var gate = new TaskCompletionSource();
        int started = 0;
        var pipeline = new Hl7Pipeline(new()
        {
            MaxDegreeOfParallelism = 4,
            RetainMessages = false,
            Output = new() { Mode = OutputMode.SingleFile, Directory = Path.Combine(_dir.Path, "out") },
        });

        var run = pipeline.RunAsync(Hl7Source.FromStrings(Enumerable.Range(1, 2000).Select(i => Adt(i, $"M{i:D4}"))), async (m, ct) =>
        {
            Interlocked.Increment(ref started);
            if (m.ControlId == "M0001") await gate.Task.WaitAsync(ct);
        }, Ct);

        await Task.Delay(500, Ct);
        int startedWhileStalled = Volatile.Read(ref started);
        gate.SetResult();
        var result = await run;

        Assert.InRange(startedWhileStalled, 1, 16); // window = max(16, 4 x 4); before the fix all 2,000 ran ahead
        Assert.Equal(2000, result.SucceededCount);
        var back = await Hl7FileReader.ReadAsync(result.SingleFile!, cancellationToken: Ct);
        Assert.Equal(Enumerable.Range(1, 2000).Select(i => $"M{i:D4}"), back.Select(m => m.ControlId));
    }

    // ----- Finding 4: symbolic links in input folders ---------------------------------------------------

    [Fact]
    public async Task Symbolic_links_in_input_folders_are_skipped_by_default()
    {
        string input = _dir.Sub("in");
        string outside = Path.Combine(_dir.Sub("private"), "secret.hl7");
        await File.WriteAllTextAsync(outside, Adt(9, "OUTSIDE"), Ct);
        await File.WriteAllTextAsync(Path.Combine(input, "real.hl7"), Adt(1, "REAL"), Ct);
        File.CreateSymbolicLink(Path.Combine(input, "link.hl7"), outside);
        Directory.CreateSymbolicLink(Path.Combine(input, "linkdir"), Path.GetDirectoryName(outside)!);

        var skipped = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(input, "*.hl7", recursive: true), Ct);
        Assert.Equal(["REAL"], skipped.SucceededMessages.Select(m => m.ControlId));

        var followed = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(input, "*.hl7", recursive: true, followSymbolicLinks: true), Ct);
        Assert.Contains("OUTSIDE", followed.SucceededMessages.Select(m => m.ControlId));
    }

    [Fact]
    public async Task Folder_transfers_skip_symbolic_links_by_default()
    {
        string src = _dir.Sub("src");
        string outside = Path.Combine(_dir.Sub("private"), "secret.hl7");
        await File.WriteAllTextAsync(outside, "secret", Ct);
        await File.WriteAllTextAsync(Path.Combine(src, "real.hl7"), "real", Ct);
        File.CreateSymbolicLink(Path.Combine(src, "link.hl7"), outside);

        var report = await new Hl7FileTransfer().TransferFolderAsync(src, [Path.Combine(_dir.Path, "dest")], cancellationToken: Ct);

        Assert.Equal(1, report.SucceededCount);
        Assert.Equal(["real.hl7"], _dir.Files("dest").Select(Path.GetFileName));
    }

    // ----- Finding 5: patient data in error text --------------------------------------------------------

    [Fact]
    public async Task Exception_text_from_modification_code_stays_out_of_Error()
    {
        var result = await new Hl7Pipeline().RunAsync(Hl7Source.FromString(Adt(1, "X")),
            m => throw new InvalidOperationException($"No match for {m["PID-5-1"]}"), Ct);

        var r = result.Messages[0];
        Assert.DoesNotContain("DOE", r.Error);
        Assert.Contains("DOE", r.Exception!.Message);
    }

    // ----- Finding 6: duplicate control IDs overwriting each other --------------------------------------

    [Theory]
    [InlineData(OverwritePolicy.Overwrite)]
    [InlineData(OverwritePolicy.Rename)]
    [InlineData(OverwritePolicy.Skip)]
    public async Task Duplicate_file_names_in_one_run_never_overwrite_each_other(OverwritePolicy policy)
    {
        var pipeline = new Hl7Pipeline(new()
        {
            MaxDegreeOfParallelism = 4,
            Output = new() { Mode = OutputMode.FilePerMessage, Directory = Path.Combine(_dir.Path, "out"), File = new() { OverwritePolicy = policy } },
        });

        var result = await pipeline.RunAsync(Hl7Source.FromStrings(Enumerable.Range(1, 20).Select(i => Adt(i, "SAME"))), Ct);

        Assert.Equal(20, result.SucceededCount);
        string[] files = _dir.Files("out");
        Assert.Equal(20, files.Length);
        var ids = new HashSet<string>();
        foreach (string f in files) ids.Add((await Hl7FileReader.ReadSingleAsync(f, cancellationToken: Ct))["PID-3"]);
        Assert.Equal(20, ids.Count); // every message's own content survived
    }

    [Fact]
    public async Task Overwrite_still_replaces_files_from_earlier_runs()
    {
        var options = new Hl7ProcessingOptions
        {
            Output = new() { Mode = OutputMode.FilePerMessage, Directory = Path.Combine(_dir.Path, "out"), File = new() { OverwritePolicy = OverwritePolicy.Overwrite } },
        };
        await new Hl7Pipeline(options).RunAsync(Hl7Source.FromString(Adt(1, "SAME")), Ct);
        await new Hl7Pipeline(options).RunAsync(Hl7Source.FromString(Adt(2, "SAME")), Ct);

        var file = Assert.Single(_dir.Files("out"));
        Assert.Equal("2", (await Hl7FileReader.ReadSingleAsync(file, cancellationToken: Ct))["PID-3"]);
    }

    // ----- Finding 7: misleading file names -------------------------------------------------------------

    [Theory]
    [InlineData("a\u202Egpj.exe", "a_gpj.exe")]
    [InlineData("zero\u200Bwidth", "zero_width")]
    [InlineData("del\u007Fchar", "del_char")]
    [InlineData("c1\u0085ctrl", "c1_ctrl")]
    public void Invisible_and_control_characters_are_removed_from_file_names(string input, string expected) =>
        Assert.Equal(expected, FileNamingStrategy.Sanitize(input));

    // ----- Finding 8: hex escapes producing control characters ------------------------------------------

    [Theory]
    [InlineData("A\\X00\\B", "A\\X00\\B")]
    [InlineData("A\\X1B5B324A\\B", "A\\X1B5B324A\\B")]
    [InlineData("A\\X0D0A\\B", "A\r\nB")]
    [InlineData("A\\X09\\B", "A\tB")]
    [InlineData("A\\XC3A9\\B", "AéB")]
    public void Hex_escapes_never_decode_to_dangerous_control_characters(string raw, string expected) =>
        Assert.Equal(expected, Hl7Encoding.Default.Unescape(raw));

    // ----- Finding 10: oversized path numbers ------------------------------------------------------------

    [Theory]
    [InlineData("PID-99999999999")]
    [InlineData("PID-100000")]
    [InlineData("PID-5(100000)")]
    [InlineData("OBX[100000]-5")]
    public void Oversized_path_numbers_are_rejected_cleanly(string path)
    {
        var m = Hl7Message.Parse(Adt(1, "X"));
        Assert.Throws<Hl7PathException>(() => m.GetValue(path));
        Assert.Throws<Hl7PathException>(() => m.SetValue(path, "x"));
    }

    [Fact]
    public void Direct_access_beyond_the_limit_is_rejected()
    {
        var pid = Hl7Message.Parse(Adt(1, "X")).GetSegment("PID")!;
        Assert.Throws<ArgumentOutOfRangeException>(() => pid.Field(Hl7Path.MaxIndex + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => pid.Field(5).Repetition(Hl7Path.MaxIndex + 1));
        Assert.Equal("", Hl7Message.Parse(Adt(1, "X")).GetValue($"PID-{Hl7Path.MaxIndex}"));
    }

    private static UnixFileMode ModeOf(string path) =>
        OperatingSystem.IsWindows() ? throw new PlatformNotSupportedException() : File.GetUnixFileMode(path);

    private sealed class ThrowingValidator : IHl7Validator
    {
        public ValidationResult Validate(Hl7Message message) => throw new NotSupportedException("validator bug");
    }
}
