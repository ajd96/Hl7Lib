using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Hl7Lib.Audit;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Retention;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;
using Hl7Lib.Validation;
using Microsoft.Win32.SafeHandles;

namespace Hl7Lib.Tests;

/// <summary>Behaviour that only Windows has: access control lists, mandatory file locks, junctions and long paths.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsTests : IDisposable
{
    private readonly TempDir _dir;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WindowsTests()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Checks Windows behaviour.");
        _dir = new TempDir();
    }

    public void Dispose() => _dir?.Dispose();

    private string Write(string folder, string name, string text = "content")
    {
        string path = Path.Combine(_dir.Sub(folder), name);
        File.WriteAllText(path, text);
        return path;
    }

    // ----- Permissions -----

    /// <summary>Creates a folder that only the current account can use, and that inherits nothing from its parent.</summary>
    private string PrivateFolder(string name)
    {
        string path = _dir.Sub(name);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
        return path;
    }

    private static SecurityIdentifier CurrentUser
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User!;
        }
    }

    private static void AssertOnlyCurrentUserHasAccess(string file)
    {
        var rules = new FileInfo(file).GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        var rule = Assert.IsType<FileSystemAccessRule>(Assert.Single(rules.Cast<AuthorizationRule>()));
        Assert.Equal(CurrentUser, rule.IdentityReference);
        Assert.True(rule.IsInherited);
    }

    [Theory]
    [InlineData(OutputMode.FilePerMessage)]
    [InlineData(OutputMode.SingleFile)]
    public async Task Output_quarantine_and_audit_files_take_the_folders_permissions(OutputMode mode)
    {
        string root = PrivateFolder("private");
        using (var sink = new JsonLinesAuditSink(Path.Combine(root, "audit")))
        {
            var options = new Hl7ProcessingOptions
            {
                Audit = sink,
                Output = new() { Mode = mode, Directory = Path.Combine(root, "out", "sub") },
                Validation = new()
                {
                    RuleSet = new Hl7RuleSet().ForAllMessages().RequireField("PID-5"),
                    OnFailure = FailureAction.Quarantine,
                    QuarantineDirectory = Path.Combine(root, "quarantine"),
                },
            };
            string invalid = TestData.Adt(2).Replace("PATIENT^TEST2", string.Empty, StringComparison.Ordinal);
            var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.Adt(1), invalid]), Ct);
            Assert.Equal((1, 1), (result.SucceededCount, result.QuarantinedCount));
        }

        Assert.Single(_dir.Files(Path.Combine("private", "out")));
        Assert.Equal(2, _dir.Files(Path.Combine("private", "quarantine")).Length);
        Assert.Single(_dir.Files(Path.Combine("private", "audit")));
        Assert.All(_dir.Files("private"), AssertOnlyCurrentUserHasAccess);
    }

    [Theory]
    [InlineData(TransferMode.Copy)]
    [InlineData(TransferMode.Move)]
    public async Task Transferred_files_take_the_destination_folders_permissions(TransferMode mode)
    {
        string source = Write("in", "a.hl7");
        string destination = PrivateFolder("private");

        var result = await new Hl7FileTransfer(new() { Mode = mode }).TransferFileAsync(source, destination, Ct);

        Assert.True(result.Succeeded, result.Error);
        AssertOnlyCurrentUserHasAccess(result.DestinationFile!);
    }

    // ----- Audit log locking -----

    private static readonly Hl7AuditEvent Event = new() { Type = Hl7AuditEventType.MessageProcessed, Outcome = "Succeeded" };

    [Fact]
    public void Audit_log_can_be_read_but_not_written_while_it_is_open()
    {
        using var sink = new JsonLinesAuditSink(_dir.Sub("audit"));
        sink.Write(Event);
        string file = Assert.Single(_dir.Files("audit"));

        using (var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
            Assert.Contains("MessageProcessed", reader.ReadToEnd());
        Assert.Throws<IOException>(() => new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite).Dispose());
        Assert.Throws<IOException>(() => File.Delete(file));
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

    [Fact]
    public void Audit_log_that_denies_writing_is_left_alone_and_the_next_name_is_used()
    {
        using (var first = new JsonLinesAuditSink(_dir.Sub("audit"))) first.Write(Event);
        string file = Assert.Single(_dir.Files("audit"));
        var security = new FileInfo(file).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.WriteData | FileSystemRights.AppendData, AccessControlType.Deny));
        new FileInfo(file).SetAccessControl(security);

        using (var second = new JsonLinesAuditSink(_dir.Sub("audit"))) second.Write(Event);

        Assert.Equal(2, _dir.Files("audit").Length);
        Assert.Single(File.ReadAllLines(file));
    }

    // ----- Files that are in use -----

    [Fact]
    public async Task Transfer_waits_for_a_file_that_is_still_being_written()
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

    [Fact]
    public async Task Move_keeps_and_reports_a_source_another_program_has_open()
    {
        string source = Write("in", "a.hl7");
        using var reader = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);

        var result = await new Hl7FileTransfer(new() { Mode = TransferMode.Move }).TransferFileAsync(source, _dir.Sub("out"), Ct);

        Assert.True(result.Succeeded);
        Assert.Contains("could not be deleted", result.Error);
        Assert.True(File.Exists(source));
        Assert.Single(_dir.Files("out"));
    }

    [Fact]
    public async Task Overwrite_leaves_a_destination_that_is_in_use_untouched()
    {
        string source = Write("in", "a.hl7", "new"), target = Write("out", "a.hl7", "old");
        var transfer = new Hl7FileTransfer(new() { OverwritePolicy = OverwritePolicy.Overwrite, RetryCount = 1, RetryDelay = TimeSpan.FromMilliseconds(10) });

        TransferResult result;
        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            result = await transfer.TransferFileAsync(source, _dir.Sub("out"), Ct);

        Assert.Equal(TransferStatus.Failed, result.Status);
        Assert.Equal([target], _dir.Files("out")); // no temporary file left behind
        Assert.Equal("old", await File.ReadAllTextAsync(target, Ct));
    }

    // Virus scanners, backups and the search index open files for a moment, often new ones, and Windows does not rename, replace or delete them then.

    [Fact]
    public async Task A_program_that_looks_at_each_new_file_does_not_make_messages_fail()
    {
        string output = _dir.Sub("out");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        int looked = 0;
        var scanner = Task.Run(() =>
        {
            var seen = new HashSet<string>();
            while (!stop.IsCancellationRequested)
            {
                foreach (string file in Directory.GetFiles(output, "*.tmp").Where(f => !seen.Contains(f)))
                {
                    try
                    {
                        using var open = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        seen.Add(file);
                        looked++;
                        Thread.Sleep(20);
                    }
                    catch (IOException)
                    {
                        // Still being written, or gone.
                    }
                }
            }
        }, Ct);

        var options = new Hl7ProcessingOptions { Output = new() { Mode = OutputMode.FilePerMessage, Directory = output } };
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings(Enumerable.Range(0, 300).Select(i => TestData.Adt(i))), Ct);
        var sent = await new Hl7FileTransfer(new() { RetryCount = 0 }).TransferFolderAsync(output, [_dir.Sub("out2")], cancellationToken: Ct);
        await stop.CancelAsync();
        await scanner;

        Assert.True(looked > 0);
        Assert.Equal([], result.Messages.Where(m => m.Status != Hl7MessageStatus.Succeeded).Select(m => m.Error));
        Assert.Equal((300, 0), (_dir.Files("out", "*.hl7").Length, _dir.Files("out", "*.tmp").Length));
        Assert.True(sent.AllSucceeded);
    }

    [Theory]
    [InlineData(TransferMode.Move)] // the source is open
    [InlineData(TransferMode.Copy)] // the file to replace is open
    public async Task A_file_that_is_open_for_a_moment_is_waited_for(TransferMode mode)
    {
        string source = Write("in", "a.hl7", "new"), target = Write("out", "a.hl7", "old");
        var reader = new FileStream(mode == TransferMode.Move ? source : target, FileMode.Open, FileAccess.Read, FileShare.Read);
        var close = Task.Run(async () =>
        {
            await Task.Delay(300, Ct);
            await reader.DisposeAsync();
        }, Ct);

        var result = await new Hl7FileTransfer(new() { Mode = mode, OverwritePolicy = OverwritePolicy.Overwrite, RetryCount = 0 }).TransferFileAsync(source, _dir.Sub("out"), Ct);
        await close;

        Assert.Equal((TransferStatus.Succeeded, null), (result.Status, result.Error));
        Assert.Equal("new", await File.ReadAllTextAsync(target, Ct));
        Assert.Equal(mode == TransferMode.Copy, File.Exists(source));
    }

    [Fact]
    public async Task A_locked_input_file_fails_alone()
    {
        Write("in", "a.hl7", TestData.Adt(1));
        string locked = Write("in", "b.hl7", TestData.Adt(2));
        using var writer = new FileStream(locked, FileMode.Open, FileAccess.Write, FileShare.None);

        var result = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(_dir.Sub("in")), Ct);

        Assert.Equal((2, 1), (result.Total, result.SucceededCount));
    }

    [Fact]
    public void Retention_reports_files_it_cannot_delete_and_carries_on()
    {
        string locked = Write("clean", "a.hl7"), readOnly = Write("clean", "b.hl7"), normal = Write("clean", "c.hl7");
        foreach (string f in new[] { locked, readOnly, normal }) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-90));
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);

        RetentionReport report;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
            report = new Hl7RetentionCleaner(new() { Directory = _dir.Sub("clean"), MaxAge = TimeSpan.FromDays(30) }).Run(Ct);
        File.SetAttributes(readOnly, FileAttributes.Normal); // so the test folder can be deleted

        Assert.Equal([locked, readOnly], report.Failures.Select(f => f.Path).Order());
        Assert.False(File.Exists(normal));
    }

    // ----- Junctions and links -----

    [Fact]
    public async Task Junctions_are_not_followed()
    {
        string outside = Write("outside", "secret.hl7", TestData.Adt(9));
        File.SetLastWriteTimeUtc(outside, DateTime.UtcNow.AddDays(-90));
        Write("in", "real.hl7", TestData.Adt(1));
        string junction = Path.Combine(_dir.Sub("in"), "junction");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", junction, _dir.Sub("outside")]) { RedirectStandardOutput = true })!)
        {
            await p.WaitForExitAsync(Ct);
            Assert.Equal(0, p.ExitCode); // junctions need no special rights
        }
        Assert.True(File.Exists(Path.Combine(junction, "secret.hl7")));

        var read = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(_dir.Sub("in"), recursive: true), Ct);
        Assert.Equal(["MSG00001"], read.SucceededMessages.Select(m => m.ControlId));

        var sent = await new Hl7FileTransfer().TransferFolderAsync(_dir.Sub("in"), [_dir.Sub("out")], recursive: true, cancellationToken: Ct);
        Assert.Single(sent.Results);

        Assert.Throws<IOException>(() => SafeRead.Open(Path.Combine(junction, "secret.hl7"), _dir.Sub("in")));

        new Hl7RetentionCleaner(new() { Directory = _dir.Sub("in"), MaxAge = TimeSpan.FromDays(30), Recursive = true, DeleteEmptyFolders = true }).Run(Ct);
        Assert.True(File.Exists(outside));
        Directory.Delete(junction);
    }

    [Fact]
    public async Task A_folder_that_is_made_to_lead_somewhere_else_is_read_there()
    {
        // Where the folder really is, is remembered from one file to the next. The folder the user names may be a junction.
        string top = Path.Combine(_dir.Path, "top");
        foreach (string place in (string[])["first", "second", "first"])
        {
            string file = Write(place, "a.hl7", place), sub = Path.Combine(_dir.Sub(place), "sub"), outside = _dir.Sub("outside");
            Write("outside", "b.hl7");
            await JunctionAsync(top, _dir.Sub(place));
            using (var read = new StreamReader(SafeRead.Open(Path.Combine(top, "a.hl7"), top))) Assert.Equal(place, await read.ReadToEndAsync(Ct));

            // Not checked by looking at the path, but only by where the opened file is.
            using (var inside = File.OpenHandle(file)) NativeFiles.ThrowIfElsewhere(top, Path.Combine(top, "a.hl7"), inside);
            using (var other = File.OpenHandle(Path.Combine(outside, "b.hl7")))
                Assert.Throws<IOException>(() => NativeFiles.ThrowIfElsewhere(top, Path.Combine(top, "b.hl7"), other));
            await JunctionAsync(sub, outside);
            Assert.Throws<IOException>(() => SafeRead.Open(Path.Combine(top, "sub", "b.hl7"), top));
            Directory.Delete(sub);
            Directory.Delete(top);
        }
    }

    private static async Task JunctionAsync(string junction, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", junction, target]) { RedirectStandardOutput = true })!;
        await p.WaitForExitAsync(Ct);
        Assert.Equal(0, p.ExitCode); // junctions need no special rights
    }

    [Fact]
    public void Symbolic_links_are_neither_read_nor_deleted()
    {
        string outside = Write("outside", "secret.hl7"), link = Path.Combine(_dir.Sub("in"), "link.hl7");
        File.SetLastWriteTimeUtc(outside, DateTime.UtcNow.AddDays(-90));
        File.CreateSymbolicLink(link, outside); // needs administrator rights or Developer Mode

        Assert.Throws<IOException>(() => SafeRead.Open(link, _dir.Sub("in")));
        var report = new Hl7RetentionCleaner(new() { Directory = _dir.Sub("in"), MaxAge = TimeSpan.FromDays(30) }).Run(Ct);

        Assert.Empty(report.Items);
        Assert.True(File.Exists(link));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void Files_that_only_look_like_links_are_not_passed_over()
    {
        // Data Deduplication, OneDrive and Azure File Sync mark files in this way. This mark is unknown to Windows, so unlike
        // theirs, the file cannot be read; but then it must be reported, not skipped.
        string file = Write("in", "patient.hl7"), link = Path.Combine(_dir.Sub("in"), "link.hl7");
        File.CreateSymbolicLink(link, Write("outside", "secret.hl7"));
        byte[] mark = new byte[28];
        BitConverter.TryWriteBytes(mark, 0x00000ABCu); // not a name for another path
        BitConverter.TryWriteBytes(mark.AsSpan(4), (ushort)4);
        Guid.NewGuid().TryWriteBytes(mark.AsSpan(8));
        using (var handle = new FileStream(file, FileMode.Open, FileAccess.Write))
            Assert.True(DeviceIoControl(handle.SafeFileHandle, 0x900A4, mark, mark.Length, 0, 0, out _, 0), Marshal.GetLastPInvokeErrorMessage());
        Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint));

        Assert.Equal([(file, null)], FolderFiles.List(_dir.Sub("in"), "*.hl7", recursive: true, followSymbolicLinks: false));
        Assert.False(NativeFiles.IsLink(file, File.GetAttributes(file)));
        Assert.True(NativeFiles.IsLink(link, File.GetAttributes(link)));

        var report = new Hl7RetentionCleaner(new() { Directory = _dir.Sub("in"), MaxAge = TimeSpan.FromDays(30), TimeProvider = new Later() }).Run(Ct);
        Assert.Equal((1, 0), (report.DeletedCount, report.FailedCount));
        Assert.Equal([link], _dir.Files("in"));
    }

    [Fact]
    public async Task Files_on_a_volume_with_data_deduplication_are_read_and_cleaned_up()
    {
        string? folder = Environment.GetEnvironmentVariable("HL7LIB_DEDUP_PATH");
        Assert.SkipWhen(folder is null, "Set HL7LIB_DEDUP_PATH to a folder with deduplicated messages.");
        string[] files = Directory.GetFiles(folder!, "*.hl7");
        Assert.NotEmpty(files);
        Assert.All(files, f => Assert.True(File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint)));

        var read = await new Hl7Pipeline().RunAsync(Hl7Source.FromFolder(folder!), Ct);
        Assert.Equal((files.Length, files.Length), (read.Total, read.SucceededCount));
        var sent = await new Hl7FileTransfer().TransferFolderAsync(folder!, [_dir.Sub("out")], cancellationToken: Ct);
        Assert.Equal(files.Length, sent.SucceededCount);

        // Not all deleted, so that the test can run again.
        var report = new Hl7RetentionCleaner(new() { Directory = folder!, MaxAge = TimeSpan.FromDays(30), DryRun = true, TimeProvider = new Later() }).Run(Ct);
        Assert.Equal((files.Length, 0), (report.Items.Count, report.FailedCount));
        if (files.Length > 3)
        {
            NativeFiles.DeleteBeneath(folder!, files[^1]);
            Assert.False(File.Exists(files[^1]));
        }
    }

    [Fact]
    public void A_folder_that_is_a_junction_for_a_moment_leads_nowhere()
    {
        // An empty folder can become a junction and a folder again without being renamed, so looking at it before or after proves nothing.
        string other = _dir.Sub("other"), root = _dir.Sub("in"), sub = _dir.Sub(Path.Combine("in", "sub"));
        for (int i = 0; i < 40; i++) Write("other", $"{i}.hl7");
        byte[] target = System.Text.Encoding.Unicode.GetBytes(@"\??\" + other), junction = new byte[20 + target.Length], none = new byte[8];
        BitConverter.TryWriteBytes(junction, 0xA0000003u);
        BitConverter.TryWriteBytes(junction.AsSpan(4), (ushort)(target.Length + 12));
        BitConverter.TryWriteBytes(junction.AsSpan(10), (ushort)target.Length);
        BitConverter.TryWriteBytes(junction.AsSpan(12), (ushort)(target.Length + 2));
        target.CopyTo(junction, 16);
        BitConverter.TryWriteBytes(none, 0xA0000003u);
        using var folder = CreateFileW(sub, 0x40000000, 7, 0, 3, 0x02200000, 0);
        Assert.False(folder.IsInvalid, Marshal.GetLastPInvokeErrorMessage());

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        long swaps = 0;
        var swapper = new Thread(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (DeviceIoControl(folder, 0x900A4, junction, junction.Length, 0, 0, out _, 0)) swaps++;
                DeviceIoControl(folder, 0x900AC, none, none.Length, 0, 0, out _, 0);
            }
        });
        swapper.Start();
        int opened = 0, deleted = 0, fooled = 0;
        var time = Stopwatch.StartNew();
        for (int i = 0; time.Elapsed.TotalSeconds < 4 || (fooled == 0 && time.Elapsed.TotalSeconds < 20); i = (i + 1) % 40)
        {
            string file = Path.Combine(sub, $"{i}.hl7");
            // What a program sees that looks at the folder and then uses the path.
            if (!File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint) && File.Exists(file)) fooled++;
            try
            {
                SafeRead.Open(file, root).Dispose();
                opened++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            try
            {
                NativeFiles.DeleteBeneath(root, file);
                deleted++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        stop.Cancel();
        swapper.Join();

        Assert.Equal((0, 0, 40), (opened, deleted, _dir.Files("other").Length));
        Assert.True(swaps > 0, "The folder never became a junction.");
        Assert.SkipUnless(fooled > 0, "The folder was never swapped at the right moment.");
    }

    [Fact]
    public void Files_are_reached_however_the_path_to_their_folder_is_written()
    {
        string folder = _dir.Sub("A folder with a long name"), junction = Path.Combine(_dir.Path, "junction");
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", junction, folder]) { RedirectStandardOutput = true })!) p.WaitForExit();
        var shorter = new char[1024];
        string shortName = new(shorter, 0, (int)GetShortPathNameW(folder, shorter, (uint)shorter.Length));
        string drive = Path.GetPathRoot(folder)!;
        string[] ways = [folder, folder + @"\", folder.ToUpperInvariant(), folder.ToLowerInvariant(), shortName, junction, @"\\?\" + folder,
            Path.Combine(folder, "..", Path.GetFileName(folder)), $@"\\localhost\{drive[0]}$\{folder[drive.Length..]}"];
        foreach (string root in ways.Where(Directory.Exists))
        {
            foreach (string name in (string[])["patient.hl7", "Zoë Å 患者.hl7", "copy.hl7"])
            {
                // Written the same way, because a share does not show at once what was done to its folder behind its back.
                string file = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Sub folder", "2026")).FullName, name);
                File.WriteAllText(file, "content");
                // Another name for the same file, in a folder of its own.
                if (name == "copy.hl7") Assert.True(CreateHardLinkW(Path.Combine(_dir.Sub("elsewhere"), Guid.NewGuid() + ".hl7"), Path.Combine(folder, "Sub folder", "2026", name), 0));
                string listed = Assert.Single(FolderFiles.List(root, "*.hl7", recursive: true, followSymbolicLinks: false)).Path;

                using (var stream = SafeRead.Open(listed, root)) Assert.Equal(7, stream.Length);
                Assert.Throws<IOException>(() => NativeFiles.DeleteBeneath(root, listed, folder: true));
                NativeFiles.DeleteBeneath(root, listed);

                Assert.False(File.Exists(file), root);
                Assert.Throws<FileNotFoundException>(() => NativeFiles.DeleteBeneath(root, listed));
            }
            NativeFiles.DeleteBeneath(root, Path.Combine(root, "Sub folder", "2026"), folder: true);
            Assert.False(Directory.Exists(Path.Combine(root, "Sub folder", "2026")));
        }
        Assert.Equal(_dir.Files("elsewhere").Length, ways.Count(Directory.Exists)); // the other names are still there
        Directory.Delete(junction);
    }

    private sealed class Later : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddDays(90);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[] input, int inputLength, nint output, int outputLength, out int returned, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string file, nint security);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetShortPathNameW(string path, [Out] char[] shortPath, uint length);

    // ----- Paths -----

    [Fact]
    public async Task Paths_longer_than_260_characters_work()
    {
        string folder = Path.Combine([_dir.Path, .. Enumerable.Repeat(new string('d', 60), 9)]);
        string? written = await Hl7FileWriter.WriteAsync(Hl7Message.Parse(TestData.AdtA01), Path.Combine(folder, "a.hl7"), cancellationToken: Ct);
        Assert.True(written!.Length > 512);

        var result = await new Hl7FileTransfer().TransferFileAsync(written, Path.Combine(folder, "copy"), Ct);
        Assert.True(result.Succeeded, result.Error);
        Assert.Single(await Hl7FileReader.ReadAsync(result.DestinationFile!, cancellationToken: Ct));

        File.SetLastWriteTimeUtc(written, DateTime.UtcNow.AddDays(-9));
        var report = new Hl7RetentionCleaner(new() { Directory = _dir.Path, MaxAge = TimeSpan.FromDays(1), Recursive = true }).Run(Ct);
        Assert.Equal((1, 0), (report.DeletedCount, report.FailedCount));
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("aux.txt")]
    [InlineData("COM1")]
    [InlineData("trailing. ")]
    [InlineData("a:stream")]
    public async Task Awkward_control_ids_become_ordinary_files(string controlId)
    {
        var options = new Hl7ProcessingOptions { Output = new() { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out") } };
        string text = TestData.Adt(1).Replace("MSG00001", controlId, StringComparison.Ordinal);

        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([text]), Ct);

        string file = Assert.Single(_dir.Files("out"));
        Assert.Equal(file, Assert.Single(result.OutputFiles));
        Assert.Equal(text, await File.ReadAllTextAsync(file, Ct));
    }
}

/// <summary>
/// Signs in to a real Windows share. Needs a share on this computer that only the test account may use, described by HL7LIB_SHARE_PATH
/// (<c>\\localhost\share</c>), HL7LIB_SHARE_FOLDER (the same folder as a local path), HL7LIB_SHARE_USER,
/// HL7LIB_SHARE_OTHER_USER (a second account, which may not use the share) and HL7LIB_SHARE_KEY (the password of both).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsShareTests : IDisposable
{
    private static readonly string? Share = Environment.GetEnvironmentVariable("HL7LIB_SHARE_PATH");
    private static readonly string Folder = Environment.GetEnvironmentVariable("HL7LIB_SHARE_FOLDER") ?? string.Empty;
    private static readonly string Key = Environment.GetEnvironmentVariable("HL7LIB_SHARE_KEY") ?? string.Empty;

    private readonly TempDir _dir;
    private readonly string _name = Guid.NewGuid().ToString("N");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WindowsShareTests()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Share is not null, "Set HL7LIB_SHARE_PATH to run the Windows share tests.");
        _dir = new TempDir();
    }

    public void Dispose() => _dir?.Dispose();

    private static NetworkShareCredential User(string? key = null) => new(Environment.GetEnvironmentVariable("HL7LIB_SHARE_USER")!, key ?? Key);
    [Fact]
    public async Task Closing_one_connection_leaves_another_to_the_same_share_working()
    {
        using var first = NetworkShareConnection.Connect(Share!, User());
        NetworkShareConnection.Connect(Share!.ToUpperInvariant(), User()).Dispose();
        await Task.Delay(TimeSpan.FromSeconds(20), Ct); // Windows ends the sign-in once the share has been idle for a while
        Assert.True(Directory.Exists(Share), "The share is out of reach.");
    }

    private static NetworkShareCredential OtherUser() => new(Environment.GetEnvironmentVariable("HL7LIB_SHARE_OTHER_USER")!, Key);

    /// <summary>
    /// The same share under another name for this computer. Windows allows one account per server name, so tests that use
    /// the share as another account, or as the account running the tests, need a name of their own.
    /// </summary>
    private static string ShareOn(string server) => $@"\\{server}\{Share!.Split('\\')[^1]}";

    private string MakeFile()
    {
        string path = Path.Combine(_dir.Sub("in"), "a.hl7");
        File.WriteAllText(path, TestData.AdtA01);
        return path;
    }

    [Fact]
    public void Folders_of_a_share_cannot_be_flushed_but_others_still_can()
    {
        using var connection = NetworkShareConnection.Connect(Share!, User());
        for (int i = 0; i < 2; i++) // the second time it is known
        {
            Assert.False(NativeFiles.FlushFolder(Share!));
            Assert.True(NativeFiles.FlushFolder(_dir.Sub("out")));
        }
    }

    [Fact]
    public async Task Copies_to_the_share_as_the_given_account()
    {
        var result = await new Hl7FileTransfer().TransferFileAsync(MakeFile(), new TransferDestination($@"{Share}\{_name}", User()), Ct);

        Assert.True(result.Succeeded, result.Error);
        string local = Path.Combine(Folder, _name, "a.hl7");
        Assert.Equal(TestData.AdtA01, await File.ReadAllTextAsync(local, Ct));
        var owner = (NTAccount)new FileInfo(local).GetAccessControl().GetOwner(typeof(NTAccount))!;
        Assert.EndsWith(User().UserName.Split('\\')[^1], owner.Value, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_folder_is_sent_to_the_share_as_the_given_account()
    {
        // A server name that no other test uses: Windows allows one account for each.
        MakeFile();
        string address = System.Net.Dns.GetHostAddresses(Environment.MachineName, System.Net.Sockets.AddressFamily.InterNetwork)[0].ToString();
        var destination = new TransferDestination($@"{ShareOn(address)}\{_name}", User());
        var report = await new Hl7FileTransfer(new() { RetryCount = 0 }).TransferFolderAsync(_dir.Sub("in"), [destination], cancellationToken: Ct);

        Assert.True(report.AllSucceeded, report.Results[0].Error);
        Assert.Equal(TestData.AdtA01, await File.ReadAllTextAsync(Path.Combine(Folder, _name, "a.hl7"), Ct));
    }

    [Fact]
    public async Task Moves_from_the_share_and_back_while_connected()
    {
        string local = Path.Combine(Directory.CreateDirectory(Path.Combine(Folder, _name)).FullName, "a.hl7");
        await File.WriteAllTextAsync(local, TestData.AdtA01, Ct);

        using (var connection = NetworkShareConnection.Connect($@"{Share}\{_name}", User()))
        {
            Assert.Equal(Share, connection.ShareRoot);
            var report = await new Hl7FileTransfer(new() { Mode = TransferMode.Move })
                .TransferFolderAsync($@"{Share}\{_name}", [_dir.Sub("out")], cancellationToken: Ct);
            Assert.True(report.AllSucceeded, report.Results[0].Error);
            Assert.Equal(1, report.SucceededCount);
        }

        Assert.False(File.Exists(local));
        Assert.Single(_dir.Files("out"));
    }

    [Fact]
    public async Task Access_ends_soon_after_the_connection_is_disposed()
    {
        string share = ShareOn(Environment.MachineName);
        using (NetworkShareConnection.Connect(share, User()))
            Assert.True(Directory.Exists(share));

        // Windows keeps an idle session for some seconds after it is disconnected, and using the share renews it.
        await Task.Delay(TimeSpan.FromSeconds(25), Ct);
        Assert.False(Directory.Exists(share));
    }

    [Fact]
    public async Task A_wrong_password_fails_once_and_is_not_repeated_in_the_error()
    {
        const string wrong = "not-the-right-one";
        var result = await new Hl7FileTransfer().TransferFileAsync(MakeFile(), new TransferDestination($@"{Share}\{_name}", User(wrong)), Ct);

        Assert.Equal((TransferStatus.Failed, 1), (result.Status, result.Attempts));
        Assert.DoesNotContain(wrong, result.Error);
        Assert.False(Directory.Exists(Path.Combine(Folder, _name)));
    }

    [Fact]
    public void The_right_password_is_accepted_right_after_a_wrong_one()
    {
        // On Windows 11 it was refused about one time in five, as if it were for a second account.
        for (int i = 0; i < 3; i++)
        {
            NetworkShareConnection.Connect(Share!, User()).Dispose();
            Assert.ThrowsAny<Exception>(() => NetworkShareConnection.Connect(Share!, User("not-the-right-one")));
            using var connection = NetworkShareConnection.Connect(Share!, User());
            Assert.True(Directory.Exists(Share));
        }
    }

    [Fact]
    public async Task An_account_without_rights_to_the_share_cannot_write_to_it()
    {
        // Windows accepts the sign-in and refuses the first use of the share.
        var result = await new Hl7FileTransfer(new() { RetryCount = 0 })
            .TransferFileAsync(MakeFile(), new TransferDestination($@"{ShareOn("127.0.0.1")}\{_name}", OtherUser()), Ct);

        Assert.Equal(TransferStatus.Failed, result.Status);
        Assert.False(Directory.Exists(Path.Combine(Folder, _name)));
    }

    [Fact]
    public void A_second_account_on_the_same_server_gets_a_clear_error()
    {
        using var first = NetworkShareConnection.Connect(Share!, User());
        var ex = Assert.Throws<Hl7Exception>(() => NetworkShareConnection.Connect(Share!, OtherUser()));
        Assert.Contains("1219", ex.Message);
    }
}
