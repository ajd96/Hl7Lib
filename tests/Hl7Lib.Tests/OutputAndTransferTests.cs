using System.Text;
using Hl7Lib.Output;
using Hl7Lib.Transfer;

namespace Hl7Lib.Tests;

public sealed class OutputTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Writes_carriage_returns_without_a_byte_order_mark()
    {
        var m = Hl7Message.Parse(TestData.AdtA01);
        string? path = await Hl7FileWriter.WriteAsync(m, Path.Combine(_dir.Path, "a.hl7"), cancellationToken: TestContext.Current.CancellationToken);

        byte[] bytes = await File.ReadAllBytesAsync(path!, TestContext.Current.CancellationToken);
        Assert.Equal((byte)'M', bytes[0]);
        Assert.Equal(TestData.AdtA01, Encoding.UTF8.GetString(bytes));
        Assert.Single(_dir.Files()); // no temp files left behind
    }

    [Fact]
    public async Task Overwrite_policies()
    {
        var ct = TestContext.Current.CancellationToken;
        var m = Hl7Message.Parse(TestData.AdtA01);
        string target = Path.Combine(_dir.Path, "a.hl7");
        await File.WriteAllTextAsync(target, "existing", ct);

        string? renamed = await Hl7FileWriter.WriteAsync(m, target, new() { OverwritePolicy = OverwritePolicy.Rename }, ct);
        Assert.Equal(Path.Combine(_dir.Path, "a_1.hl7"), renamed);

        Assert.Null(await Hl7FileWriter.WriteAsync(m, target, new() { OverwritePolicy = OverwritePolicy.Skip }, ct));
        await Assert.ThrowsAsync<IOException>(() => Hl7FileWriter.WriteAsync(m, target, new() { OverwritePolicy = OverwritePolicy.Fail }, ct));
        Assert.Equal("existing", await File.ReadAllTextAsync(target, ct));

        await Hl7FileWriter.WriteAsync(m, target, new() { OverwritePolicy = OverwritePolicy.Overwrite }, ct);
        Assert.Equal(TestData.AdtA01, await File.ReadAllTextAsync(target, ct));
        Assert.Equal(2, _dir.Files().Length);
    }

    [Fact]
    public async Task Writes_a_batch_file_that_reads_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var messages = Enumerable.Range(1, 3).Select(i => Hl7Message.Parse(TestData.Adt(i)));
        string? path = await Hl7FileWriter.WriteManyAsync(messages, Path.Combine(_dir.Path, "batch.hl7"),
            envelope: new BatchEnvelopeOptions { SendingApplication = "HL7LIB", ControlId = "B1" }, cancellationToken: ct);

        string text = await File.ReadAllTextAsync(path!, ct);
        string[] lines = text.Split('\r', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("FHS|^~\\&|HL7LIB|", lines[0]);
        Assert.Contains("|batch.hl7||B1", lines[0]);
        Assert.StartsWith("BHS|^~\\&|HL7LIB|", lines[1]);
        Assert.Equal("BTS|3", lines[^2]);
        Assert.Equal("FTS|1", lines[^1]);

        var back = await Hl7FileReader.ReadAsync(path!, cancellationToken: ct);
        Assert.Equal(["MSG00001", "MSG00002", "MSG00003"], back.Select(m => m.ControlId));
    }

    [Theory]
    [InlineData("ADT^A01", "ADT^A01")]
    [InlineData("a:b/c\\d*e?f\"g<h>i|j", "a_b_c_d_e_f_g_h_i_j")]
    [InlineData("CON", "_CON")]
    [InlineData("  name. ", "name")]
    [InlineData("", "message")]
    public void File_names_are_valid_on_every_os(string input, string expected) =>
        Assert.Equal(expected, FileNamingStrategy.Sanitize(input));
}

public sealed class TransferTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private string MakeFile(string sub, string name, string content = "MSH|^~\\&|A\r")
    {
        string path = Path.Combine(_dir.Sub(sub), name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Copies_with_checksum_and_preserves_timestamp()
    {
        string src = MakeFile("src", "a.hl7");
        File.SetLastWriteTimeUtc(src, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        var result = await new Hl7FileTransfer(new() { PreserveTimestamps = true }).TransferFileAsync(src, Path.Combine(_dir.Path, "dest"), TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(64, result.Sha256!.Length);
        Assert.Equal(File.ReadAllText(src), File.ReadAllText(result.DestinationFile!));
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), File.GetLastWriteTimeUtc(result.DestinationFile!));
        Assert.True(File.Exists(src));
        Assert.Single(_dir.Files("dest"));
    }

    [Fact]
    public async Task Existing_destination_file_fails_by_default_and_honours_policies()
    {
        var ct = TestContext.Current.CancellationToken;
        string src = MakeFile("src", "a.hl7", "new");
        MakeFile("dest", "a.hl7", "old");
        string dest = Path.Combine(_dir.Path, "dest");

        var failed = await new Hl7FileTransfer().TransferFileAsync(src, dest, ct);
        Assert.Equal(TransferStatus.Failed, failed.Status);
        Assert.Equal(1, failed.Attempts); // not retried

        var skipped = await new Hl7FileTransfer(new() { OverwritePolicy = OverwritePolicy.Skip }).TransferFileAsync(src, dest, ct);
        Assert.Equal(TransferStatus.Skipped, skipped.Status);

        var renamed = await new Hl7FileTransfer(new() { OverwritePolicy = OverwritePolicy.Rename }).TransferFileAsync(src, dest, ct);
        Assert.EndsWith("a_1.hl7", renamed.DestinationFile);

        await new Hl7FileTransfer(new() { OverwritePolicy = OverwritePolicy.Overwrite }).TransferFileAsync(src, dest, ct);
        Assert.Equal("new", File.ReadAllText(Path.Combine(dest, "a.hl7")));
    }

    [Fact]
    public async Task Move_deletes_the_source_only_after_every_destination_succeeds()
    {
        var ct = TestContext.Current.CancellationToken;
        string src = MakeFile("src", "a.hl7");
        var transfer = new Hl7FileTransfer(new() { Mode = TransferMode.Move });

        var report = await transfer.TransferFilesAsync([src], [Path.Combine(_dir.Path, "d1"), Path.Combine(_dir.Path, "d2")], ct);

        Assert.True(report.AllSucceeded);
        Assert.Equal(2, report.SucceededCount);
        Assert.False(File.Exists(src));

        string src2 = MakeFile("src", "b.hl7");
        MakeFile("d2", "b.hl7"); // d2 will fail (file exists)
        report = await transfer.TransferFilesAsync([src2], [Path.Combine(_dir.Path, "d1"), Path.Combine(_dir.Path, "d2")], ct);
        Assert.Equal(1, report.FailedCount);
        Assert.True(File.Exists(src2));
    }

    [Fact]
    public async Task Folder_transfer_recreates_sub_folders_and_ignores_temp_files()
    {
        MakeFile("src", "a.hl7");
        MakeFile(Path.Combine("src", "2026", "12"), "b.HL7");
        MakeFile("src", "c.txt");
        MakeFile("src", "d.hl7.1234abcd.tmp");

        var report = await new Hl7FileTransfer().TransferFolderAsync(Path.Combine(_dir.Path, "src"),
            [Path.Combine(_dir.Path, "dest")], "*.hl7", recursive: true, TestContext.Current.CancellationToken);

        Assert.Equal(2, report.SucceededCount);
        Assert.True(File.Exists(Path.Combine(_dir.Path, "dest", "a.hl7")));
        Assert.True(File.Exists(Path.Combine(_dir.Path, "dest", "2026", "12", "b.HL7")));
        Assert.Equal(2, _dir.Files("dest").Length);
    }

    [Fact]
    public async Task Transient_errors_are_retried_then_reported()
    {
        string src = MakeFile("src", "a.hl7");
        string blocker = MakeFile("x", "not-a-folder"); // a file where a folder is expected: an I/O error each time

        var transfer = new Hl7FileTransfer(new() { RetryCount = 2, RetryDelay = TimeSpan.FromMilliseconds(10) });
        var result = await transfer.TransferFileAsync(src, Path.Combine(blocker, "sub"), TestContext.Current.CancellationToken);

        Assert.Equal(TransferStatus.Failed, result.Status);
        Assert.Equal(3, result.Attempts);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Missing_source_fails_without_retrying()
    {
        var result = await new Hl7FileTransfer().TransferFileAsync(Path.Combine(_dir.Path, "missing.hl7"),
            Path.Combine(_dir.Path, "dest"), TestContext.Current.CancellationToken);
        Assert.Equal(TransferStatus.Failed, result.Status);
        Assert.Equal(1, result.Attempts);
    }

    [Fact]
    public async Task Credentials_need_windows_or_a_mounted_share()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Checks the macOS/Linux behaviour.");
        string src = MakeFile("src", "a.hl7");
        var dest = new TransferDestination(@"\\server\share\in", new NetworkShareCredential(@"DOMAIN\svc", "secret"));

        var result = await new Hl7FileTransfer().TransferFileAsync(src, dest, TestContext.Current.CancellationToken);

        Assert.Equal(TransferStatus.Failed, result.Status);
        Assert.Contains("mount", result.Error);
    }

    [Fact]
    public void Credential_ToString_hides_the_password()
    {
        var c = new NetworkShareCredential(@"DOMAIN\svc", "secret");
        Assert.DoesNotContain("secret", c.ToString());
        Assert.Contains("svc", c.ToString());
    }

    [Theory]
    [InlineData(@"\\SERVER-B\Inbound\HL7", @"\\SERVER-B\Inbound")]
    [InlineData("//server/share/a/b", @"\\server\share")]
    [InlineData(@"\\server", null)]
    [InlineData(@"C:\Out", null)]
    [InlineData("/mnt/hl7", null)]
    public void Share_roots_are_found(string path, string? expected) =>
        Assert.Equal(expected, NetworkPaths.GetShareRoot(path));
}
