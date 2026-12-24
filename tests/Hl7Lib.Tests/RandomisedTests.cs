using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;

namespace Hl7Lib.Tests;

/// <summary>
/// Random settings while something else keeps opening the files without sharing them, as virus scanners and backup
/// programs do, mostly on Windows. Anything may fail, but nothing may be lost or reported wrongly.
/// </summary>
public sealed class RandomisedTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Body(int i) => $"MSH|^~\\&|A|B|C|D|20260101||ADT^A01|M{i}|P|2.5.1\rNTE|1||{new string((char)('a' + i), i == 3 ? 90_000 : 50)}\r";

    private string NameOf(int i) => Path.Combine(_dir.Sub(i % 3 == 0 ? Path.Combine("in", "sub") : "in"), $"f{i}.hl7");

    private int WriteInput(Random random)
    {
        int files = 1 + random.Next(8);
        for (int i = 0; i < files; i++) File.WriteAllText(NameOf(i), Body(i));
        return files;
    }

    /// <summary>Does the work while files anywhere in the test folder are briefly held open.</summary>
    private async Task<T> WhileFilesAreHeldAsync<T>(int seed, Func<Task<T>> work)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var holder = Task.Run(() =>
        {
            var random = new Random(seed);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var files = Directory.GetFiles(_dir.Path, "*", SearchOption.AllDirectories);
                    if (files.Length == 0) continue;
                    using var held = new FileStream(files[random.Next(files.Length)], FileMode.Open, FileAccess.Read, FileShare.None);
                    Thread.Sleep(random.Next(4));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Gone or in use: try another.
                }
            }
        }, CancellationToken.None);
        try
        {
            return await work();
        }
        finally
        {
            await stop.CancelAsync();
            await holder;
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task Transfers_lose_nothing_while_files_are_held_open(int seed)
    {
        var random = new Random(seed);
        int files = WriteInput(random);
        var options = new TransferOptions
        {
            Mode = (TransferMode)random.Next(2),
            RetryCount = random.Next(3),
            RetryDelay = TimeSpan.FromMilliseconds(1),
            OverwritePolicy = (OverwritePolicy)random.Next(4),
            VerifyChecksum = random.Next(2) == 0,
        };
        var destinations = new[] { "d1", "d2" }.Take(1 + random.Next(2)).Select(d => new TransferDestination(_dir.Sub(d))).ToList();

        var report = await WhileFilesAreHeldAsync(seed, () => new Hl7FileTransfer(options).TransferFolderAsync(_dir.Sub("in"), destinations, recursive: true, cancellationToken: Ct));

        for (int i = 0; i < files; i++)
        {
            var results = report.Results.Where(r => r.SourceFile == NameOf(i)).ToList();
            Assert.NotEmpty(results);
            Assert.All(results.Where(r => r.Succeeded), r => Assert.Equal(Body(i), File.ReadAllText(r.DestinationFile!)));
            if (options.Mode == TransferMode.Copy || !results.All(r => r.Succeeded)) Assert.Equal(Body(i), File.ReadAllText(NameOf(i)));
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task Pipelines_report_what_happened_while_files_are_held_open(int seed)
    {
        var random = new Random(seed);
        int files = WriteInput(random);
        var options = new Hl7ProcessingOptions { MaxDegreeOfParallelism = 1 + random.Next(3) };
        bool combined = random.Next(3) == 0;
        options.Output.Mode = combined ? OutputMode.SingleFile : OutputMode.FilePerMessage;
        options.Output.Directory = _dir.Sub("out");
        options.Output.File.OverwritePolicy = (OverwritePolicy)random.Next(4);
        if (random.Next(2) == 0)
        {
            options.Transfer.Destinations.Add(_dir.Sub("d1"));
            options.Transfer.RetryDelay = TimeSpan.FromMilliseconds(1);
        }

        var result = await WhileFilesAreHeldAsync(seed, () => new Hl7Pipeline(options).RunAsync(Hl7Source.FromFolder(_dir.Sub("in"), recursive: true), cancellationToken: Ct));

        Assert.Equal(files, result.Total);
        foreach (var message in result.Messages)
        {
            Assert.Equal(message.Succeeded, message.Error is null);
            if (!message.Succeeded) continue;
            int i = int.Parse(Path.GetFileNameWithoutExtension(message.SourceId)[1..]);
            Assert.Contains(Body(i), File.ReadAllText((combined ? result.SingleFile : message.OutputFile)!), StringComparison.Ordinal);
        }
    }

    /// <summary>Makes random changes to one field through every way in, and compares it with plain nested lists.</summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    public void Fields_changed_in_any_way_match_a_simple_model(int seed)
    {
        var random = new Random(seed);
        string[] texts = ["", "A", "b c", "x|y", "^", "&~", "\\", "\\F\\", "é\r\n", "\"\""];
        string[] encoded = ["", "A", "B^C", "&", "D&E^F", "^^", "\\F\\"];
        var message = Hl7Message.Parse("MSH|^~\\&|A|B|C|D|20260101||ADT^A01|1|P|2.5.1\rNTE|1||A^B&C~D|end\r");
        var segment = message.Segments[1];
        List<List<List<string>>> model = Split("A^B&C~D"); // repetitions, components, sub-components, all as encoded text

        for (int step = 0; step < 300; step++)
        {
            if (random.Next(10) == 0)
            {
                message = message.Clone(); // back to a field that has not been split
                segment = message.Segments[1];
            }
            var field = segment.Field(3);
            int r = 1 + random.Next(3), c = 1 + random.Next(3), s = 1 + random.Next(3);
            string text = texts[random.Next(texts.Length)], raw = encoded[random.Next(encoded.Length)], escaped = message.Encoding.Escape(text);
            switch (random.Next(14))
            {
                case 0: field.Value = text; model = [[[escaped]]]; break;
                case 1: field.Raw = raw + "~" + raw; model = Split(raw + "~" + raw); break;
                case 2: field.Repetition(r).Value = text; Grow(r); model[r - 1] = [[escaped]]; break;
                case 3: field.Repetition(r).Raw = raw; Grow(r); model[r - 1] = Split(raw)[0]; break;
                case 4: field.Repetition(r).Component(c).Value = text; Grow(r, c); model[r - 1][c - 1] = [escaped]; break;
                case 5: field.Repetition(r).Component(c).Raw = "P&Q"; Grow(r, c); model[r - 1][c - 1] = ["P", "Q"]; break;
                case 6: field.Repetition(r).Component(c).SetSubComponent(s, text); Grow(r, c, s); model[r - 1][c - 1][s - 1] = escaped; break;
                case 7:
                    field.AddRepetition(text);
                    if (model.Count == 1 && model[0].TrueForAll(x => x.TrueForAll(string.IsNullOrEmpty))) model.Clear();
                    model.Add([[escaped]]);
                    break;
                case 8:
                    field.RemoveRepetition(r);
                    if (r <= model.Count) model.RemoveAt(r - 1);
                    if (model.Count == 0) model = [[[""]]];
                    break;
                case 9: message.SetValue($"NTE-3({r})-{c}-{s}", text); Grow(r, c, s); model[r - 1][c - 1][s - 1] = escaped; break;
                case 10: message.SetValue($"NTE-3({r})-{c}", text); Grow(r, c); model[r - 1][c - 1] = [escaped]; break;
                case 11: message.SetRawValue($"NTE-3({r})", raw); Grow(r); model[r - 1] = Split(raw)[0]; break;
                case 12: segment.SetRawValue(3, raw); model = Split(raw); break;
                default: _ = field.Repetitions.Count; break;
            }

            string expected = string.Join('~', model.Select(x => string.Join('^', x.Select(y => string.Join('&', y)))));
            string part = r <= model.Count && c <= model[r - 1].Count && s <= model[r - 1][c - 1].Count ? model[r - 1][c - 1][s - 1] : "";
            Assert.Equal(expected, segment.GetRawValue(3));
            Assert.Equal(part, message.GetRawValue($"NTE-3({r})-{c}-{s}"));
            Assert.Equal(model.TrueForAll(x => x.TrueForAll(y => y.TrueForAll(string.IsNullOrEmpty))), segment.Field(3).IsEmpty);
            Assert.Equal(segment.GetValue(3), segment.Field(3).Value);
            Assert.Equal($"NTE|1||{expected}|end", segment.ToString());
            Assert.Equal(message.ToString(), message.Clone().ToString());
            if (random.Next(3) == 0 && r <= model.Count && c <= model[r - 1].Count)
            {
                var component = segment.Field(3).Repetition(r).Component(c);
                Assert.Equal(message.Encoding.Unescape(part), component.GetSubComponent(s));
                Assert.Equal(model[r - 1][c - 1].Count, component.SubComponentCount);
            }
        }

        void Grow(int repetitions, int components = 1, int subComponents = 1)
        {
            while (model.Count < repetitions) model.Add([[""]]);
            while (model[repetitions - 1].Count < components) model[repetitions - 1].Add([""]);
            while (model[repetitions - 1][components - 1].Count < subComponents) model[repetitions - 1][components - 1].Add("");
        }

        static List<List<List<string>>> Split(string raw) =>
            [.. raw.Split('~').Select(x => x.Split('^').Select(y => y.Split('&').ToList()).ToList())];
    }

    public static TheoryData<int> Seeds() => [.. Enumerable.Range(1, 25)];
}
