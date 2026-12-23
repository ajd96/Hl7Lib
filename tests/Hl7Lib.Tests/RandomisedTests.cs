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

    public static TheoryData<int> Seeds() => [.. Enumerable.Range(1, 25)];
}
