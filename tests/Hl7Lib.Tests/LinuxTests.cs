using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Hl7Lib.Audit;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Retention;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;
using Hl7Lib.Validation;

namespace Hl7Lib.Tests;

/// <summary>Behaviour that only Linux has: file modes, advisory file locks, symbolic links and names Windows does not allow.</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxTests : IDisposable
{
    private const UnixFileMode Mode0640 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
    private const UnixFileMode Mode0750 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
    private const UnixFileMode Everyone = (UnixFileMode)0b111_111_111;

    private readonly TempDir _dir;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public LinuxTests()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Checks Linux behaviour.");
        _dir = new TempDir();
    }

    public void Dispose() => _dir?.Dispose();

    private string Write(string folder, string name, string text = "content")
    {
        string path = Path.Combine(_dir.Sub(folder), name);
        File.WriteAllText(path, text);
        return path;
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string program, params string[] arguments)
    {
        using var p = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        string output = await p.StandardOutput.ReadToEndAsync(Ct);
        await p.WaitForExitAsync(Ct);
        return (p.ExitCode, output);
    }

    // ----- Renaming, devices and folders that cannot be read -----

    [Fact]
    public void Renaming_never_replaces_a_file()
    {
        string from = Write("a", "x.hl7", "new"), to = Write("b", "x.hl7", "old");
        Assert.Equal(false, NativeFiles.TryRenameNoReplace(from, to));
        Assert.Equal(("new", "old"), (File.ReadAllText(from), File.ReadAllText(to)));
        File.Delete(to);
        Assert.Equal(true, NativeFiles.TryRenameNoReplace(from, to));
        Assert.Equal((false, "new"), (File.Exists(from), File.ReadAllText(to)));
    }

    [Fact]
    public async Task Devices_are_refused()
    {
        var report = await new Hl7FileTransfer(new() { RetryCount = 0 }).TransferFileAsync("/dev/zero", _dir.Sub("out"), Ct);
        Assert.Equal((TransferStatus.Failed, "Not a regular file."), (report.Status, report.Error));
    }

    [Fact]
    public async Task Folders_that_cannot_be_read_are_reported()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "Root may read every folder.");
        const string text = "MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1\r";
        Write("in", "a.hl7", text);
        string hidden = Path.GetDirectoryName(Write("in/hidden", "b.hl7", text))!, root = _dir.Sub("in");
        var retention = new RetentionOptions { Directory = root, MaxAge = TimeSpan.FromHours(1), Recursive = true };
        try
        {
            File.SetUnixFileMode(hidden, UnixFileMode.None);
            var result = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(root, recursive: true), Ct);
            Assert.Equal((1, 1), (result.SucceededCount, result.InvalidCount));
            Assert.Equal(hidden, result.Messages.Single(m => !m.Succeeded).SourcePath);
            var report = await new Hl7FileTransfer().TransferFolderAsync(root, [_dir.Sub("out")], recursive: true, cancellationToken: Ct);
            Assert.Equal((1, 1), (report.SucceededCount, report.FailedCount));
            Assert.Equal(hidden, new Hl7RetentionCleaner(retention).Run(Ct).Failures.Single().Path);

            File.SetUnixFileMode(root, UnixFileMode.UserExecute);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(root), Ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new Hl7FileTransfer().TransferFolderAsync(root, [_dir.Sub("out")], cancellationToken: Ct));
            Assert.Throws<UnauthorizedAccessException>(() => new Hl7RetentionCleaner(retention).Run(Ct));
        }
        finally
        {
            File.SetUnixFileMode(root, Mode0750);
            File.SetUnixFileMode(hidden, Mode0750);
        }
    }

    [Fact]
    public async Task Starting_programs_does_not_make_finished_files_look_unfinished()
    {
        // For a moment, a new process holds everything its parent has open, including a file that is just being written.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var starter = Task.Run(async () => { while (!stop.IsCancellationRequested) await RunAsync("true"); }, Ct);
        try
        {
            string path = Path.Combine(_dir.Path, "a.hl7");
            for (int i = 0; i < 3_000; i++)
            {
                await File.WriteAllTextAsync(path, "content", Ct);
                await SafeRead.Open(path).DisposeAsync();
            }
        }
        finally
        {
            await stop.CancelAsync();
            await starter;
        }
    }

    [Fact]
    public async Task A_file_that_is_let_go_soon_is_waited_for()
    {
        // On a busy computer, a new process holds a finished file for longer than a moment.
        string path = Write("in", "a.hl7", "content");
        for (int i = 0; i < 5; i++)
        {
            var held = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            var release = new Thread(() => { Thread.Sleep(80); held.Dispose(); });
            release.Start();
            await SafeRead.Open(path).DisposeAsync();
            release.Join();
        }
        // What is written until then counts as it is, not as a change afterwards.
        var last = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        var sender = new Thread(() => { Thread.Sleep(50); RandomAccess.Write(last, "content that is longer"u8, 0); last.Dispose(); });
        sender.Start();
        var sent = await new Hl7FileTransfer(new() { RetryCount = 0 }).TransferFileAsync(path, _dir.Sub("out"), Ct);
        sender.Join();
        Assert.True(sent.Succeeded, sent.Error);
        Assert.Equal("content that is longer", await File.ReadAllTextAsync(sent.DestinationFile!, Ct));

        using var longer = File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        Assert.Throws<IOException>(() => SafeRead.Open(path));
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData("printf more >> \"$1\"", true)]
    [InlineData("printf CONTENT > \"$1\"", true)] // as long as before
    public async Task A_change_after_a_file_was_opened_is_noticed(string change, bool noticed)
    {
        string path = Write("in", "a.hl7", "content");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        await using var file = SafeRead.Open(path, null, out var date);
        var read = await SafeRead.ReadBoundedAsync(file, 100, Ct);
        await RunAsync("sh", "-c", change, "sh", path);
        Assert.Equal(noticed, SafeRead.HasChanged(file, read!.Value.Length, date));
    }

    [Fact]
    public async Task A_file_as_large_as_the_limit_is_read()
    {
        string path = Write("in", "a.hl7", "content");
        Assert.Equal(7, (await SafeRead.ReadFileAsync(path, null, 7, Ct))?.Length);
        Assert.Null(await SafeRead.ReadFileAsync(path, null, 6, Ct));
    }

    [Fact]
    public async Task Half_a_message_is_never_read_or_sent_when_the_file_is_written_again()
    {
        // The sender starts when the file has just been opened here, when nobody was writing it.
        string first = "MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1\r", rest = "PID|1||12345\rZZZ|END\r", path = Write("in", "a.hl7", first + rest);
        using var sender = Process.Start(new ProcessStartInfo("sh", ["-c", "while :; do { printf %s \"$2\"; sleep 0.001; printf %s \"$3\"; } > \"$1\"; sleep 0.001; done", "sh", path, first, rest]))!;
        try
        {
            var read = new List<string>();
            var transfer = new Hl7FileTransfer(new() { OverwritePolicy = OverwritePolicy.Overwrite, RetryCount = 8, RetryDelay = TimeSpan.FromMilliseconds(1) });
            for (var time = Stopwatch.StartNew(); time.Elapsed.TotalSeconds < 3;)
            {
                var run = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(_dir.Sub("in")), Ct);
                // The error of a file that is always in use is fine, and the content of half a file is not.
                Assert.All(run.Messages, m => Assert.True(m.Succeeded || m.Error!.StartsWith("The file could not be read", StringComparison.Ordinal), m.Error));
                read.AddRange(run.SucceededMessages.Select(m => m.ToString()));
                var sent = await transfer.TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("out")], cancellationToken: Ct);
                if (sent.AllSucceeded) read.Add(await File.ReadAllTextAsync(Path.Combine(_dir.Sub("out"), "a.hl7"), Ct));
            }
            Assert.NotEmpty(read);
            Assert.All(read, text => Assert.Equal(first + rest, text));
        }
        finally
        {
            sender.Kill(entireProcessTree: true);
            await sender.WaitForExitAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Files_in_a_folder_that_only_lists_names_fail_alone()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "Root may read every folder.");
        const string text = "MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1\r";
        File.SetLastWriteTimeUtc(Write("in", "a.hl7", text), DateTime.UtcNow.AddDays(-9));
        string closed = Path.GetDirectoryName(Write("in/closed", "b.hl7", text))!, root = _dir.Sub("in");
        File.SetUnixFileMode(closed, UnixFileMode.UserRead); // names can be listed, but nothing about the files
        try
        {
            var age = TimeSpan.FromSeconds(1);
            var run = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(root, recursive: true, minFileAge: age), Ct);
            Assert.Equal((1, 1), (run.SucceededCount, run.InvalidCount));

            var sent = await new Hl7FileTransfer(new() { RetryCount = 0, MinFileAge = age }).TransferFolderAsync(root, [_dir.Sub("out")], recursive: true, cancellationToken: Ct);
            Assert.Equal((1, 1), (sent.SucceededCount, sent.FailedCount));

            var cleaned = new Hl7RetentionCleaner(new() { Directory = root, MaxAge = TimeSpan.FromDays(1), Recursive = true }).Run(Ct);
            Assert.Equal((1, 1), (cleaned.DeletedCount, cleaned.FailedCount));
        }
        finally
        {
            File.SetUnixFileMode(closed, Mode0750);
        }
    }

    [Fact]
    public async Task A_full_disk_leaves_no_temporary_files_and_ends_the_run_with_a_report()
    {
        string disk = _dir.Sub("disk");
        Assert.SkipUnless(Environment.IsPrivilegedProcess && (await RunAsync("sh", "-c", "mount -t tmpfs -o size=200k tmpfs \"$1\"", "sh", disk)).ExitCode == 0, "Needs to mount a small disk.");
        try
        {
            string text = "MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M1|P|2.5.1\rNTE|1||" + new string('x', 5_000) + "\r";
            var options = new Hl7ProcessingOptions { Output = { Mode = OutputMode.SingleFile, Directory = disk } };
            var run = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings(Enumerable.Repeat(text, 100)), Ct);
            Assert.True(run.WasStopped);
            Assert.Equal(0, run.SucceededCount);
            Assert.Empty(Directory.GetFiles(disk));

            // A message that is lost must not spoil the lines after it, and closing the log must not throw.
            string fill = Path.Combine(disk, "fill");
            using (var audit = new JsonLinesAuditSink(disk))
            {
                audit.Write(new() { Type = Hl7AuditEventType.RunStarted, SourceId = "first" });
                Assert.Throws<IOException>(() => File.WriteAllBytes(fill, new byte[400_000]));
                Assert.Throws<IOException>(() => audit.Write(new() { Type = Hl7AuditEventType.RunStarted, SourceId = "lost", Detail = new string('x', 9_000) }));
                File.Delete(fill);
                audit.Write(new() { Type = Hl7AuditEventType.RunStarted, SourceId = "last" });
                Assert.Throws<IOException>(() => File.WriteAllBytes(fill, new byte[400_000]));
                for (int i = 0; i < 3; i++) Assert.ThrowsAny<IOException>(() => { for (int n = 0; n < 100; n++) audit.Write(new() { Type = Hl7AuditEventType.RunStarted, SourceId = "more" }); });
            }
            string[] lines = File.ReadAllLines(Directory.GetFiles(disk, "audit-*")[0]);
            Assert.Contains("\"first\"", lines[0], StringComparison.Ordinal);
            var last = lines.Single(l => l.Contains("\"last\"", StringComparison.Ordinal));
            Assert.Equal("last", JsonElement.Parse(last).GetProperty("sourceId").GetString());
        }
        finally
        {
            await RunAsync("umount", disk);
        }
    }

    [Fact]
    public async Task A_program_in_another_language_that_is_still_writing_is_noticed()
    {
        string path = Path.Combine(_dir.Sub("in"), "x.hl7");
        using var p = Process.Start(new ProcessStartInfo("sh", ["-c", "exec 3>\"$1\"; printf 'MSH|half' >&3; echo ready; read x", "sh", path]) { RedirectStandardInput = true, RedirectStandardOutput = true })!;
        Assert.Equal("ready", await p.StandardOutput.ReadLineAsync(Ct));
        Assert.Throws<IOException>(() => SafeRead.Open(path).Dispose());
        p.StandardInput.Close();
        await p.WaitForExitAsync(Ct);
        SafeRead.Open(path).Dispose();
    }

    // ----- Permissions -----

    [Theory]
    [InlineData(OutputMode.FilePerMessage)]
    [InlineData(OutputMode.SingleFile)]
    public async Task Output_quarantine_and_audit_files_cannot_be_read_by_other_accounts(OutputMode mode)
    {
        using (var sink = new JsonLinesAuditSink(Path.Combine(_dir.Path, "new", "audit")))
        {
            var options = new Hl7ProcessingOptions
            {
                Audit = sink,
                Output = new() { Mode = mode, Directory = Path.Combine(_dir.Path, "new", "out", "sub") },
                Validation = new()
                {
                    RuleSet = new Hl7RuleSet().ForAllMessages().RequireField("PID-5"),
                    OnFailure = FailureAction.Quarantine,
                    QuarantineDirectory = Path.Combine(_dir.Path, "new", "quarantine"),
                },
            };
            string invalid = TestData.Adt(2).Replace("PATIENT^TEST2", string.Empty, StringComparison.Ordinal);
            var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.Adt(1), invalid]), Ct);
            Assert.Equal((1, 1), (result.SucceededCount, result.QuarantinedCount));
        }

        string[] files = _dir.Files("new");
        Assert.Equal(4, files.Length); // the output, the quarantined message and its report, the audit log
        Assert.All(files, f => Assert.Equal(Mode0640, File.GetUnixFileMode(f)));
        Assert.All(Directory.GetDirectories(_dir.Path, "*", SearchOption.AllDirectories), d => Assert.Equal(Mode0750, File.GetUnixFileMode(d)));
    }

    [Theory]
    [InlineData(TransferMode.Copy)]
    [InlineData(TransferMode.Move)]
    public async Task Transferred_files_do_not_keep_a_looser_mode(TransferMode mode)
    {
        string source = Write("in", "a.hl7");
        File.SetUnixFileMode(source, Everyone);

        var result = await new Hl7FileTransfer(new() { Mode = mode }).TransferFileAsync(source, Path.Combine(_dir.Path, "out"), Ct);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(Mode0640, File.GetUnixFileMode(result.DestinationFile!));
    }

    [Fact]
    public async Task Another_account_is_refused_by_the_system()
    {
        Assert.SkipUnless(Environment.IsPrivilegedProcess, "Needs root, to act as another account.");
        string folder = _dir.Sub("open");
        File.SetUnixFileMode(folder, Everyone); // so only the file's own mode protects it
        string? file = await Hl7FileWriter.WriteAsync(Hl7Message.Parse(TestData.AdtA01), Path.Combine(folder, "a.hl7"), cancellationToken: Ct);
        string open = Write("open", "open.txt");

        // Alpine's own setpriv cannot switch account, but its su can without asking for a password.
        const string readAsNobody = """
            as_nobody='setpriv --reuid=65534 --regid=65534 --clear-groups'
            if $as_nobody true 2>/dev/null; then exec $as_nobody cat "$1"; fi
            exec su -s /bin/sh nobody -c 'cat "$1"' sh "$1"
            """;
        int exitCode = (await RunAsync("sh", "-c", readAsNobody, "sh", open)).ExitCode;
        Assert.SkipWhen(exitCode == 127, "Needs setpriv or su."); // 127: command not found
        Assert.Equal(0, exitCode);
        Assert.NotEqual(0, (await RunAsync("sh", "-c", readAsNobody, "sh", file!)).ExitCode);
    }

    // ----- Audit log locking -----

    private static readonly Hl7AuditEvent Event = new() { Type = Hl7AuditEventType.MessageProcessed, Outcome = "Succeeded" };

    [Fact]
    public async Task Audit_log_can_be_read_by_other_tools_but_not_written_by_dotnet_while_it_is_open()
    {
        using var sink = new JsonLinesAuditSink(_dir.Sub("audit"));
        sink.Write(Event);
        string file = Assert.Single(_dir.Files("audit"));

        Assert.Contains("MessageProcessed", (await RunAsync("tail", "-n", "1", file)).Output);
        Assert.Throws<IOException>(() => new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read).Dispose());
    }

    [Fact]
    public void Audit_writers_sharing_a_folder_get_a_file_each()
    {
        using var one = new JsonLinesAuditSink(_dir.Sub("audit"));
        using var two = new JsonLinesAuditSink(_dir.Sub("audit"));
        for (int i = 0; i < 20; i++)
        {
            one.Write(Event);
            two.Write(Event);
        }
        one.Dispose();
        two.Dispose();

        string[] files = _dir.Files("audit");
        Assert.Equal(2, files.Length);
        Assert.All(files, f => Assert.Equal(20, File.ReadAllLines(f).Length));
    }

    [Theory]
    [InlineData("mv \"$1\" \"$1.old\"", 2, 2)]
    [InlineData("mv \"$1\" \"$1.old\"; echo other > \"$1\"", 2, 3)]
    [InlineData("rm \"$1\"", 0, 2)]
    [InlineData("cp \"$1\" \"$1.old\"; truncate -s 0 \"$1\"", 2, 2)]
    [InlineData("echo other >> \"$1\"", 0, 5)]
    [InlineData("printf other >> \"$1\"", 0, 5)]
    public async Task Audit_log_that_is_rotated_while_it_is_open_loses_nothing(string rotate, int before, int after)
    {
        string file;
        using (var sink = new JsonLinesAuditSink(_dir.Sub("audit")))
        {
            sink.Write(Event);
            sink.Write(Event);
            file = Assert.Single(_dir.Files("audit"));
            Assert.Equal(0, (await RunAsync("sh", "-c", rotate, "sh", file)).ExitCode);
            sink.Write(Event);
            sink.Write(Event);
        }

        string[] Lines(string path) => File.Exists(path) ? File.ReadAllLines(path) : [];
        string[] old = Lines(file + ".old"), current = Lines(file);
        Assert.Equal((before, after), (old.Length, current.Length));
        Assert.All(old.Concat(current), line => Assert.True(line == "other" || line == Event.ToJson(), line));
    }

    [Fact]
    public void Audit_logs_that_are_rotated_under_several_writers_lose_nothing()
    {
        const int writers = 6, events = 1500;
        string folder = _dir.Sub("audit"), old = _dir.Sub("old");
        int rotated = 0, written = 0;
        var threads = Enumerable.Range(0, writers).Select(w => new Thread(() =>
        {
            using var sink = new JsonLinesAuditSink(folder);
            // On a busy computer the writers could be done before the logs have been moved often enough.
            for (int i = 0; i < events || Volatile.Read(ref rotated) <= writers; i++)
            {
                sink.Write(Event with { ControlId = $"{w}-{i}" });
                Interlocked.Increment(ref written);
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        while (threads.Exists(t => t.IsAlive))
        {
            foreach (string file in Directory.GetFiles(folder)) File.Move(file, Path.Combine(old, $"{rotated++}.jsonl"));
        }

        var lines = _dir.Files("audit").Concat(_dir.Files("old")).SelectMany(File.ReadAllLines).ToList();
        Assert.Equal(written, lines.Count);
        Assert.Equal(written, lines.Distinct().Count());
        Assert.All(lines, line => Assert.EndsWith("}", line, StringComparison.Ordinal));
    }

    [Fact]
    public void Lines_added_between_opening_and_locking_an_audit_log_are_kept()
    {
        // On a mounted share a log can be opened while another writer still has it. That writer's last lines come after.
        string file = Write("audit", "audit-20261223.jsonl", "one\n");
        using (var log = JsonLinesAuditSink.OpenToShare(file, new FileStreamOptions()))
        {
            using (var other = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) other.Write("two\n"u8);

            Assert.False(JsonLinesAuditSink.LockAndGoToEnd(log));
            log.Write("three\n"u8);
        }
        Assert.Equal(["one", "two", "three"], File.ReadAllLines(file));
    }

    /// <summary>Several writers keep opening and closing logs in one folder.</summary>
    [Fact]
    public async Task Audit_writers_that_come_and_go_lose_nothing()
    {
        string folder = _dir.Sub("audit");
        var time = TimeSpan.FromSeconds(1);
        var clock = Stopwatch.StartNew();
        var written = await Task.WhenAll(Enumerable.Range(0, 3).Select(writer => Task.Run(() =>
        {
            var ids = new List<string>();
            while (clock.Elapsed < time)
            {
                using (var sink = new JsonLinesAuditSink(folder))
                {
                    for (int i = 0; i < 2; i++)
                    {
                        ids.Add($"{writer}-{ids.Count}");
                        sink.Write(Event with { SourceId = ids[^1] });
                    }
                }
                Thread.Sleep(Random.Shared.Next(5));
            }
            return ids;
        }, Ct)));
        var found = Directory.GetFiles(folder).SelectMany(File.ReadAllLines)
            .Select(line => JsonElement.Parse(line).GetProperty("sourceId").GetString()!);
        Assert.Equal(written.SelectMany(w => w).Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Audit_log_that_denies_writing_is_left_alone_and_the_next_name_is_used()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "Root may write to every file.");
        using (var first = new JsonLinesAuditSink(_dir.Sub("audit"))) first.Write(Event);
        string file = Assert.Single(_dir.Files("audit"));
        File.SetUnixFileMode(file, UnixFileMode.UserRead);

        using (var second = new JsonLinesAuditSink(_dir.Sub("audit"))) second.Write(Event);

        Assert.Equal(2, _dir.Files("audit").Length);
        Assert.Single(File.ReadAllLines(file));
    }

    // ----- Files that are in use: Linux only stops other .NET programs, and lets open files be replaced and deleted -----

    [Fact]
    public async Task Transfer_waits_for_a_file_that_a_dotnet_program_is_still_writing()
    {
        string source = Write("in", "a.hl7");
        var transfer = new Hl7FileTransfer(new() { RetryCount = 8, RetryDelay = TimeSpan.FromMilliseconds(50) });

        Task<TransferResult> running;
        using (new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            running = transfer.TransferFileAsync(source, _dir.Sub("out"), Ct);
            await Task.Delay(120, Ct);
        }
        var result = await running;

        Assert.True(result.Succeeded, result.Error);
        Assert.True(result.Attempts > 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_copy_keeps_the_date_of_the_file_that_was_copied(bool replace)
    {
        var date = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        string source = Path.Combine(_dir.Sub("in"), "big.hl7"), other = Path.Combine(_dir.Sub("in"), "other.txt"), output = _dir.Sub("out");
        await File.WriteAllBytesAsync(source, new byte[30_000_000], Ct);
        await File.WriteAllTextAsync(other, "x", Ct);
        File.SetLastWriteTimeUtc(source, date);

        var copy = Task.Run(() => new Hl7FileTransfer(new() { PreserveTimestamps = true }).TransferFilesAsync([source], [output], Ct), Ct);
        // As soon as the copy has started, the file's name is gone or stands for another file. A missing file is dated 1601.
        while (!copy.IsCompleted && Directory.GetFiles(output).Length == 0) await Task.Yield();
        if (replace) File.Move(other, source, overwrite: true);
        else File.Delete(source);

        Assert.True((await copy).AllSucceeded);
        Assert.Equal((date, 30_000_000), (File.GetLastWriteTimeUtc(Path.Combine(output, "big.hl7")), new FileInfo(Path.Combine(output, "big.hl7")).Length));
    }

    [Fact]
    public async Task Move_and_overwrite_do_not_disturb_a_program_that_is_reading()
    {
        string source = Write("in", "a.hl7", "new"), target = Write("out", "a.hl7", "old");
        using var sourceReader = new StreamReader(new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read));
        using var targetReader = new StreamReader(new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read));

        var result = await new Hl7FileTransfer(new() { Mode = TransferMode.Move, OverwritePolicy = OverwritePolicy.Overwrite })
            .TransferFileAsync(source, _dir.Sub("out"), Ct);

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(result.Error);
        Assert.False(File.Exists(source));
        Assert.Equal("new", await File.ReadAllTextAsync(target, Ct));
        Assert.Equal("new", await sourceReader.ReadToEndAsync(Ct));
        Assert.Equal("old", await targetReader.ReadToEndAsync(Ct));
    }

    [Fact]
    public async Task Locked_and_unreadable_input_files_fail_alone()
    {
        Write("in", "a.hl7", TestData.Adt(1));
        string locked = Write("in", "b.hl7", TestData.Adt(2)), unreadable = Write("in", "c.hl7", TestData.Adt(3));
        File.SetUnixFileMode(unreadable, UnixFileMode.None);
        using var writer = new FileStream(locked, FileMode.Open, FileAccess.Write, FileShare.None);

        var result = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(_dir.Sub("in")), Ct);

        // Root may read every file, whatever its mode.
        Assert.Equal((3, Environment.IsPrivilegedProcess ? 2 : 1), (result.Total, result.SucceededCount));
    }

    [Fact]
    public async Task Move_and_retention_report_files_they_may_not_delete()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "Root may delete every file.");
        string source = Write("in", "a.hl7");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddDays(-90));
        File.SetUnixFileMode(_dir.Sub("in"), UnixFileMode.UserRead | UnixFileMode.UserExecute); // deleting needs write access to the folder

        var moved = await new Hl7FileTransfer(new() { Mode = TransferMode.Move }).TransferFileAsync(source, _dir.Sub("out"), Ct);
        var cleaned = new Hl7RetentionCleaner(new() { Directory = Path.Combine(_dir.Path, "in"), MaxAge = TimeSpan.FromDays(30) }).Run(Ct);
        File.SetUnixFileMode(Path.Combine(_dir.Path, "in"), Mode0750); // so the test folder can be deleted

        Assert.True(moved.Succeeded);
        Assert.Contains("could not be deleted", moved.Error);
        Assert.Equal([source], cleaned.Failures.Select(f => f.Path));
        Assert.True(File.Exists(source));
    }

    // ----- Links -----

    [Fact]
    public async Task Linked_folders_are_not_followed()
    {
        string outside = Write("outside", "secret.hl7", TestData.Adt(9));
        File.SetLastWriteTimeUtc(outside, DateTime.UtcNow.AddDays(-90));
        Write("in", "real.hl7", TestData.Adt(1));
        Directory.CreateSymbolicLink(Path.Combine(_dir.Sub("in"), "link"), _dir.Sub("outside"));
        Directory.CreateSymbolicLink(Path.Combine(_dir.Sub("in"), "loop"), _dir.Sub("in"));
        Assert.True(File.Exists(Path.Combine(_dir.Path, "in", "link", "secret.hl7")));

        var read = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(_dir.Sub("in"), recursive: true), Ct);
        Assert.Equal(["MSG00001"], read.SucceededMessages.Select(m => m.ControlId));

        var sent = await new Hl7FileTransfer().TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("out")], recursive: true, cancellationToken: Ct);
        Assert.Single(sent.Results);

        new Hl7RetentionCleaner(new() { Directory = _dir.Sub("in"), MaxAge = TimeSpan.FromDays(30), Recursive = true, DeleteEmptyFolders = true }).Run(Ct);
        Assert.True(File.Exists(outside));
        Assert.True(Directory.Exists(Path.Combine(_dir.Path, "in", "link")));
    }

    // ----- Paths and names -----

    [Fact]
    public async Task Paths_longer_than_1000_characters_work()
    {
        string folder = Path.Combine([_dir.Path, .. Enumerable.Repeat(new string('d', 200), 5)]);
        string? written = await Hl7FileWriter.WriteAsync(Hl7Message.Parse(TestData.AdtA01), Path.Combine(folder, "a.hl7"), cancellationToken: Ct);
        Assert.True(written!.Length > 1000);

        var result = await new Hl7FileTransfer().TransferFileAsync(written, Path.Combine(folder, "copy"), Ct);
        Assert.True(result.Succeeded, result.Error);
        Assert.Single(await Hl7FileReader.ReadAsync(result.DestinationFile!, cancellationToken: Ct));
    }

    [Theory]
    [InlineData("-rf")]
    [InlineData("$(id)")]
    [InlineData("../../x")]
    [InlineData("患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者患者")]
    public async Task Awkward_control_ids_become_ordinary_files(string controlId)
    {
        var options = new Hl7ProcessingOptions { Output = new() { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out") } };
        string text = TestData.Adt(1).Replace("MSG00001", controlId, StringComparison.Ordinal);

        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([text]), Ct);

        string file = Assert.Single(_dir.Files("out"));
        Assert.Equal(file, Assert.Single(result.OutputFiles));
        Assert.Equal(text, await File.ReadAllTextAsync(file, Ct));
    }

    [Fact]
    public async Task A_control_id_that_starts_with_a_dot_does_not_make_a_hidden_file()
    {
        var options = new Hl7ProcessingOptions { Output = new() { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out") } };
        string text = TestData.Adt(1).Replace("MSG00001", ".X1", StringComparison.Ordinal);
        await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([text]), Ct);

        Assert.Equal("_X1.hl7", Path.GetFileName(Assert.Single(_dir.Files("out"))));
        Assert.Equal(1, (await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(_dir.Sub("out")), Ct)).SucceededCount);
        Assert.Equal(1, (await new Hl7FileTransfer().TransferFolderAsync(_dir.Sub("out"), [_dir.Sub("sent")], cancellationToken: Ct)).SucceededCount);
    }

    [Fact]
    public async Task Names_that_differ_only_in_case_are_separate_files()
    {
        Write("in", "a.hl7", TestData.Adt(1));
        Write("in", "A.HL7", TestData.Adt(2));

        var read = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(_dir.Sub("in")), Ct);
        Assert.Equal(2, read.SucceededCount);

        var sent = await new Hl7FileTransfer().TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("out")], cancellationToken: Ct);
        Assert.Equal(2, sent.SucceededCount);
        Assert.Equal(2, _dir.Files("out").Length);
    }

    [Fact]
    public async Task A_file_name_that_is_not_utf8_fails_alone()
    {
        Write("in", "good.hl7", TestData.Adt(1));
        var made = await RunAsync("sh", "-c", "printf 'MSH|' > \"$1/$(printf 'bad\\377.hl7')\"", "sh", _dir.Sub("in"));
        Assert.Equal(0, made.ExitCode);

        var result = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(_dir.Sub("in")), Ct);

        Assert.Equal((2, 1), (result.Total, result.SucceededCount));
    }

    [Fact]
    public async Task An_expired_file_whose_date_cannot_be_read_is_reported()
    {
        // The folder's path is short enough for Linux, but not the file's (4,096 bytes).
        string root = _dir.Sub("in"), step = new('d', 200);
        int steps = (4_000 - root.Length) / 201;
        string script = $"cd \"$1\" && for i in $(seq {steps}); do mkdir {step} && cd {step} || exit 1; done; echo x > {new string('f', 240)}.hl7";
        Assert.Equal(0, (await RunAsync("sh", "-c", script, "sh", root)).ExitCode);
        try
        {
            var report = new Hl7RetentionCleaner(new() { Directory = root, MaxAge = TimeSpan.FromDays(1), Recursive = true }).Run(Ct);
            Assert.Equal((0, 1), (report.DeletedCount, report.FailedCount));
        }
        finally
        {
            // Alpine's rm cannot delete folders this deep either, so take one level out at a time.
            string shorten = $"cd \"$1\" && while [ -d {step}/{step} ]; do mv {step}/{step} next && rmdir {step} && mv next {step} || exit 1; done; rm -rf {step}";
            Assert.Equal(0, (await RunAsync("sh", "-c", shorten, "sh", root)).ExitCode);
        }
    }

    [Fact]
    public async Task Files_under_a_name_that_is_not_utf8_are_not_missed_silently()
    {
        string root = _dir.Sub("in");
        var made = await RunAsync("sh", "-c", "cd \"$1\" && d=$(printf 'sub\\377') && mkdir \"$d\" && echo x > \"$d/a.hl7\" && f=$(printf 'bad\\377.hl7') && echo x > \"$f\" && touch -t 202001010000 \"$f\" \"$d/a.hl7\"", "sh", root);
        Assert.Equal(0, made.ExitCode);

        var run = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(root, recursive: true), Ct);
        Assert.Equal((2, 0), (run.Total, run.SucceededCount));
        var sent = await new Hl7FileTransfer(new() { RetryCount = 0 }).TransferFolderAsync(root, [_dir.Sub("out")], recursive: true, cancellationToken: Ct);
        Assert.Equal((2, 2), (sent.Results.Count, sent.FailedCount));
        var cleaned = new Hl7RetentionCleaner(new() { Directory = root, MaxAge = TimeSpan.FromDays(1), Recursive = true }).Run(Ct);
        Assert.Equal((0, 2), (cleaned.DeletedCount, cleaned.FailedCount));
    }

    [Fact]
    public async Task A_new_file_that_another_program_opens_at_once_is_still_written()
    {
        // Linux creates a file first and locks it after that: a program that watches the folder can get in between.
        string folder = _dir.Sub("watched");
        using var stop = new CancellationTokenSource();
        var watchers = Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                foreach (string file in Directory.EnumerateFiles(folder))
                {
                    try
                    {
                        using var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
                    }
                    catch (IOException)
                    {
                        // Gone or in use.
                    }
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        try
        {
            for (int i = 0; i < 10_000; i++)
            {
                string path = Path.Combine(folder, $"{i}.tmp");
                using (var file = SafeFile.CreateNew(path, FilePermissions.Default)) file.WriteByte(1);
                Assert.Equal(1, new FileInfo(path).Length);
                File.Delete(path);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(watchers);
        }
    }
}

/// <summary>
/// Uses a real SMB share or NFS export that Linux has mounted (<c>mount -t cifs</c> or <c>nfs</c>). HL7LIB_MOUNT_PATH is a mount whose account
/// may write, HL7LIB_MOUNT_FOLDER is the shared folder itself on this computer, and HL7LIB_MOUNT_READONLY_PATH is a mount of it whose
/// account may only read. The tests of a disk need the first only, and matter most on an NTFS one (<c>mount -t ntfs3</c>).
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxShareTests : IDisposable
{
    private static readonly string? Mount = Environment.GetEnvironmentVariable("HL7LIB_MOUNT_PATH");
    private static readonly string Folder = Environment.GetEnvironmentVariable("HL7LIB_MOUNT_FOLDER") ?? string.Empty;
    private static readonly string ReadOnlyMount = Environment.GetEnvironmentVariable("HL7LIB_MOUNT_READONLY_PATH") ?? string.Empty;

    private readonly TempDir _dir;
    private readonly string _name = Guid.NewGuid().ToString("N");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public LinuxShareTests()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() && Mount is not null, "Set HL7LIB_MOUNT_PATH to run the Linux share tests.");
        _dir = new TempDir();
    }

    public void Dispose() => _dir?.Dispose();

    private string OnShare => Path.Combine(Mount!, _name);

    private string MakeFile(string name = "a.hl7", string text = TestData.AdtA01)
    {
        string path = Path.Combine(_dir.Sub("in"), name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public async Task Copies_to_the_share()
    {
        var result = await new Hl7FileTransfer().TransferFileAsync(MakeFile(), OnShare, Ct);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(["a.hl7"], Directory.GetFiles(Path.Combine(Folder, _name)).Select(Path.GetFileName)); // and no temporary file
        Assert.Equal(TestData.AdtA01, await File.ReadAllTextAsync(Path.Combine(Folder, _name, "a.hl7"), Ct));
    }

    [Fact]
    public async Task Moves_from_the_share()
    {
        Directory.CreateDirectory(OnShare);
        // Written by another system, not through this mount.
        await File.WriteAllTextAsync(Path.Combine(Folder, _name, "a.hl7"), TestData.AdtA01, Ct);

        var report = await new Hl7FileTransfer(new() { Mode = TransferMode.Move }).TransferFolderAsync(OnShare, [_dir.Sub("out")], cancellationToken: Ct);

        Assert.True(report.AllSucceeded && report.Results[0].Error is null, report.Results[0].Error); // the error says if the source was kept
        Assert.Empty(Directory.GetFiles(Path.Combine(Folder, _name)));
        Assert.Single(_dir.Files("out"));
    }

    [Fact]
    public void Renaming_on_the_share_never_replaces_a_file()
    {
        Directory.CreateDirectory(OnShare);
        string from = Path.Combine(OnShare, "new.tmp"), to = Path.Combine(OnShare, "a.hl7");
        File.WriteAllText(from, "new");
        File.WriteAllText(to, "old");
        Assert.Equal(false, NativeFiles.TryRenameNoReplace(from, to)); // null: the share cannot do it
        Assert.Equal("old", File.ReadAllText(to));
        File.Delete(to);
        Assert.Equal(true, NativeFiles.TryRenameNoReplace(from, to));
    }

    [Fact]
    public void The_clean_up_works_on_the_share()
    {
        Directory.CreateDirectory(Path.Combine(OnShare, "sub"));
        string file = Path.Combine(OnShare, "sub", "a.hl7");
        File.WriteAllText(file, "old");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-9));
        var report = new Hl7RetentionCleaner(new() { Directory = OnShare, MaxAge = TimeSpan.FromDays(1), Recursive = true, DeleteEmptyFolders = true }).Run(Ct);
        Assert.Equal((1, 0), (report.DeletedCount, report.FailedCount));
        Assert.False(Directory.Exists(Path.Combine(OnShare, "sub")));
    }

    [Fact]
    public async Task A_rename_on_the_share_counts_as_done_when_only_the_answer_got_lost()
    {
        Directory.CreateDirectory(OnShare);
        for (int i = 0; i < 5; i++)
        {
            string temp = Path.Combine(OnShare, $"{i}.hl7.12345678.tmp"), target = Path.Combine(OnShare, $"{i}.hl7");
            await using (var file = SafeFile.CreateNew(temp, null))
            {
                await file.WriteAsync("content"u8.ToArray(), Ct);
                file.Flush(flushToDisk: true);
            }
            Assert.True(SafeFile.Confirm(temp, target, () =>
            {
                File.Move(temp, target);
                throw new IOException("The network name is no longer available.");
            }));

            await File.WriteAllTextAsync(temp, "another", Ct); // as long as the first
            Assert.Throws<IOException>(() => SafeFile.Confirm(temp, target, () =>
            {
                File.Delete(temp);
                throw new IOException("The network name is no longer available.");
            }));
        }
    }

    [Fact]
    public async Task A_disk_that_changes_while_it_is_listed_gives_each_file_once()
    {
        Directory.CreateDirectory(OnShare);
        for (int i = 0; i < 200; i++) await File.WriteAllTextAsync(Path.Combine(OnShare, $"m{i:D3}-{new string('x', i % 60)}.hl7"), TestData.Adt(i), Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var other = Task.Run(() =>
        {
            for (int n = 0; !stop.IsCancellationRequested; n++)
            {
                string file = Path.Combine(OnShare, $"{n * 7919 % 676}.txt");
                File.WriteAllText(file, "x");
                File.Move(file, file + ".done", overwrite: true);
            }
        }, Ct);
        try
        {
            for (int run = 0; run < 5; run++)
            {
                var files = FolderFiles.List(OnShare, "*.hl7", recursive: true, followSymbolicLinks: false).ToList();
                Assert.Equal((200, 200), (files.Count, files.Distinct().Count()));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await other;
            Directory.Delete(OnShare, recursive: true);
        }
    }

    [Fact]
    public async Task A_program_that_is_still_writing_is_noticed_on_a_disk()
    {
        Directory.CreateDirectory(OnShare);
        string path = Path.Combine(OnShare, "a.hl7");
        await File.WriteAllTextAsync(path, TestData.AdtA01, Ct);
        string type = (await File.ReadAllLinesAsync("/proc/mounts", Ct)).Select(l => l.Split(' ')).Where(l => path.StartsWith(l[1], StringComparison.Ordinal)).MaxBy(l => l[1].Length)![2];
        Assert.SkipWhen(type is "cifs" or "smb3" or "nfs" or "nfs4", "Linux cannot tell on a network share.");
        SafeRead.Open(path).Dispose();
        using (var writer = Process.Start(new ProcessStartInfo("sh", ["-c", "exec 3>>\"$1\"; echo; read x", "sh", path]) { RedirectStandardInput = true, RedirectStandardOutput = true })!)
        {
            await writer.StandardOutput.ReadLineAsync(Ct);
            Assert.Throws<IOException>(() => SafeRead.Open(path).Dispose());
            writer.StandardInput.Close();
            await writer.WaitForExitAsync(Ct);
        }
        SafeRead.Open(path).Dispose();
    }

    [Fact]
    public async Task Existing_files_on_the_share_are_kept_or_replaced_as_asked()
    {
        async Task<TransferResult> Send(string text, OverwritePolicy policy) =>
            await new Hl7FileTransfer(new() { OverwritePolicy = policy }).TransferFileAsync(MakeFile(text: text), OnShare, Ct);
        string first = Path.Combine(OnShare, "a.hl7");

        Assert.Equal(TransferStatus.Succeeded, (await Send("one", OverwritePolicy.Fail)).Status);
        Assert.Equal(TransferStatus.Failed, (await Send("two", OverwritePolicy.Fail)).Status);
        Assert.Equal(TransferStatus.Skipped, (await Send("two", OverwritePolicy.Skip)).Status);
        Assert.Equal("one", await File.ReadAllTextAsync(first, Ct));
        Assert.Equal(Path.Combine(OnShare, "a_1.hl7"), (await Send("two", OverwritePolicy.Rename)).DestinationFile);
        Assert.Equal(TransferStatus.Succeeded, (await Send("three", OverwritePolicy.Overwrite)).Status);
        Assert.Equal("three", await File.ReadAllTextAsync(first, Ct));
        Assert.Equal(2, Directory.GetFiles(OnShare).Length);
    }

    [Fact]
    public async Task Pipeline_reads_from_writes_to_and_audits_on_the_share()
    {
        string input = Path.Combine(OnShare, "in");
        Directory.CreateDirectory(input);
        for (int i = 1; i <= 20; i++) await File.WriteAllTextAsync(Path.Combine(input, $"{i}.hl7"), TestData.Adt(i), Ct);

        using (var sink = new JsonLinesAuditSink(Path.Combine(OnShare, "audit")))
        {
            var options = new Hl7ProcessingOptions { MaxDegreeOfParallelism = 4, Audit = sink, Output = new() { Mode = OutputMode.FilePerMessage, Directory = Path.Combine(OnShare, "out") } };
            var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromFolder(input), Ct);
            Assert.Equal((20, 0L), (result.SucceededCount, result.AuditFailures));
        }

        Assert.Equal(20, Directory.GetFiles(Path.Combine(Folder, _name, "out"), "*.hl7").Length);
        Assert.Equal(22, File.ReadAllLines(Assert.Single(Directory.GetFiles(Path.Combine(Folder, _name, "audit")))).Length);
    }

    [Fact]
    public void Audit_writers_on_the_share_get_a_file_each()
    {
        var e = new Hl7AuditEvent { Type = Hl7AuditEventType.MessageProcessed, Outcome = "Succeeded" };
        using (var one = new JsonLinesAuditSink(OnShare))
        using (var two = new JsonLinesAuditSink(OnShare))
        {
            one.Write(e);
            Assert.Throws<IOException>(() => SafeRead.Open(Assert.Single(Directory.GetFiles(OnShare)))); // still being written
            for (int i = 0; i < 20; i++)
            {
                one.Write(e);
                two.Write(e);
            }
        }

        string[] files = Directory.GetFiles(Path.Combine(Folder, _name));
        Assert.Equal([20, 21], files.Select(f => File.ReadAllLines(f).Length).Order());
    }

    [Fact]
    public async Task An_account_that_may_only_read_the_share_can_copy_from_it_but_not_to_it()
    {
        Directory.CreateDirectory(OnShare);
        await File.WriteAllTextAsync(Path.Combine(OnShare, "a.hl7"), TestData.AdtA01, Ct);
        string readOnly = Path.Combine(ReadOnlyMount, _name);

        var from = await new Hl7FileTransfer().TransferFileAsync(Path.Combine(readOnly, "a.hl7"), _dir.Sub("out"), Ct);
        var to = await new Hl7FileTransfer(new() { RetryCount = 0 }).TransferFileAsync(MakeFile("b.hl7"), readOnly, Ct);

        Assert.True(from.Succeeded, from.Error);
        Assert.Equal(TransferStatus.Failed, to.Status);
        Assert.Single(Directory.GetFiles(Path.Combine(Folder, _name)));
    }
}
