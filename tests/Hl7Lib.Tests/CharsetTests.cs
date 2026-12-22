using System.Text;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Sources;

namespace Hl7Lib.Tests;

public sealed class CharsetTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private static string Message(string charset, string name, string id = "1") =>
        $"MSH|^~\\&|A|B|C|D|2026||ADT^A01|{id}|P|2.5.1||||||{charset}\rPID|1||1||{name}\r";

    private async Task<Hl7ProcessingResult> RunFile(byte[] bytes, Encoding? output = null)
    {
        string file = Path.Combine(_dir.Path, "in.hl7");
        await File.WriteAllBytesAsync(file, bytes, Ct);
        return await new Hl7Pipeline(new() { Output = new() { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out"), File = new() { TextEncoding = output } } })
            .RunAsync(Hl7Source.FromFile(file), cancellationToken: Ct);
    }

    [Theory]
    [InlineData("8859/1", "iso-8859-1", "MÜLLER^JOSÉ")]
    [InlineData("8859/2", "iso-8859-2", "ŁUKASZ^ŻÓŁĆ")]
    [InlineData("8859/15", "iso-8859-15", "ŒUVRE^€")]
    [InlineData("GB 18030-2000", "gb18030", "王^小明")]
    [InlineData("UNICODE UTF-8", "utf-8", "MÜLLER^王")]
    [InlineData("", "utf-8", "MÜLLER^王")]
    public async Task Files_are_read_and_written_in_the_character_set_the_message_declares(string charset, string encodingName, string name)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        byte[] bytes = Encoding.GetEncoding(encodingName).GetBytes(Message(charset, name));

        var result = await RunFile(bytes);

        Assert.Equal(1, result.SucceededCount);
        Assert.Equal(name, result.Messages[0].Message!.GetSegment("PID")!.Field(5).Raw);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(result.Messages[0].OutputFile!, Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("UNICODE UTF-8")]
    [InlineData("NOT-A-CHARSET")]
    public async Task Text_that_does_not_fit_its_character_set_fails_instead_of_being_corrupted(string charset)
    {
        var result = await RunFile(Encoding.Latin1.GetBytes(Message(charset, "MÜLLER")));

        var message = Assert.Single(result.Messages);
        Assert.Equal(Hl7MessageStatus.Invalid, message.Status); // as for any unreadable input
        Assert.Contains("MSH-18", message.Error);
        Assert.Empty(_dir.Files("out"));
    }

    [Fact]
    public async Task Characters_the_output_encoding_cannot_represent_fail_the_message()
    {
        var result = await RunFile(Encoding.UTF8.GetBytes(Message("UNICODE UTF-8", "王")), Encoding.Latin1);

        Assert.Equal(1, result.FailedCount);
        Assert.Empty(_dir.Files("out"));
    }

    [Fact]
    public void A_batch_can_mix_character_sets()
    {
        byte[] bytes = [.. Encoding.Latin1.GetBytes(Message("8859/1", "MÜLLER")), .. Encoding.UTF8.GetBytes(Message("UNICODE UTF-8", "王"))];
        var messages = Hl7Parser.ParseMany(Hl7Charset.Decode(bytes));
        Assert.Equal(["MÜLLER", "王"], messages.Select(m => m["PID-5"]));
    }

    [Fact]
    public void A_byte_order_mark_wins()
    {
        string text = Message("8859/1", "MÜLLER");
        Assert.Equal(text, Hl7Charset.Decode([.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(text)]));
        Assert.Equal(text, Hl7Charset.Decode([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text)]));
    }

    [Fact]
    public async Task Reader_limits_the_file_size()
    {
        string file = Path.Combine(_dir.Path, "big.hl7");
        await File.WriteAllTextAsync(file, TestData.AdtA01, Ct);
        await Assert.ThrowsAsync<IOException>(() => Hl7FileReader.ReadSingleAsync(file, maxBytes: 100, cancellationToken: Ct));
        Assert.Equal("DOE", (await Hl7FileReader.ReadSingleAsync(file, cancellationToken: Ct))["PID-5.1"]);
    }

    [Fact]
    public async Task Iso_2022_text_is_refused_unless_the_encoding_is_given()
    {
        var japanese = CodePagesEncodingProvider.Instance.GetEncoding("iso-2022-jp")!;
        byte[] bytes = japanese.GetBytes(Message("ASCII~ISO IR87", "山田^太郎"));

        Assert.Equal(Hl7MessageStatus.Invalid, Assert.Single((await RunFile(bytes)).Messages).Status);
        Assert.Equal("山田^太郎", Hl7Message.Parse(Hl7Charset.Decode(bytes, japanese))["PID-5"]);
    }
}
