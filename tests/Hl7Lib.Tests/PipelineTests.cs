using System.Collections.Concurrent;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;
using Hl7Lib.Validation;

namespace Hl7Lib.Tests;

public sealed class PipelineTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IEnumerable<string> Messages(int count) => Enumerable.Range(1, count).Select(i => TestData.Adt(i));

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task Processes_in_memory_and_returns_results_in_input_order(int parallelism)
    {
        var pipeline = new Hl7Pipeline(new() { MaxDegreeOfParallelism = parallelism });

        var result = await pipeline.RunAsync(Hl7Source.FromStrings(Messages(500)), m => m["MSH-5"] = "NEWAPP", Ct);

        Assert.Equal(500, result.SucceededCount);
        Assert.Equal(Enumerable.Range(0, 500).Select(i => (long)i), result.Messages.Select(r => r.Index));
        Assert.Equal(Enumerable.Range(1, 500).Select(i => $"MSG{i:D5}"), result.SucceededMessages.Select(m => m.ControlId));
        Assert.All(result.SucceededMessages, m => Assert.Equal("NEWAPP", m["MSH-5"]));
    }

    [Fact]
    public async Task Parallel_runs_use_more_than_one_worker()
    {
        int busy = 0, most = 0;
        var pipeline = new Hl7Pipeline(new() { MaxDegreeOfParallelism = 4 });

        await pipeline.RunAsync(Hl7Source.FromStrings(Messages(40)), async (m, ct) =>
        {
            int now = Interlocked.Increment(ref busy);
            lock (pipeline) most = Math.Max(most, now);
            await Task.Delay(20, ct);
            Interlocked.Decrement(ref busy);
        }, Ct);

        // Counting threads would not do: on a busy computer one thread can serve all the workers.
        Assert.InRange(most, 2, 4);
    }

    [Fact]
    public async Task Folder_to_one_file_per_message()
    {
        string input = _dir.Sub("in");
        foreach (var (text, i) in Messages(5).Select((t, i) => (t, i)))
            await File.WriteAllTextAsync(Path.Combine(input, $"msg{i}.hl7"), text.Replace("\r", "\r\n"), Ct);
        await File.WriteAllTextAsync(Path.Combine(input, "two.hl7"), TestData.Adt(6) + TestData.Adt(7), Ct);

        var pipeline = new Hl7Pipeline(new()
        {
            MaxDegreeOfParallelism = 4,
            Output = new() { Mode = OutputMode.FilePerMessage, Directory = Path.Combine(_dir.Path, "out") },
        });
        var result = await pipeline.RunAsync(Hl7Source.FromFolder(input), m => m["PID-5-1"] = "CHANGED", Ct);

        Assert.Equal(7, result.SucceededCount);
        Assert.Contains(result.Messages, r => r.SourceId == "two.hl7#2");
        string[] files = _dir.Files("out");
        Assert.Equal(Enumerable.Range(1, 7).Select(i => $"MSG{i:D5}.hl7"), files.Select(Path.GetFileName));

        var written = await Hl7FileReader.ReadSingleAsync(files[0], cancellationToken: Ct);
        Assert.Equal("CHANGED", written["PID-5-1"]);
        Assert.DoesNotContain('\n', await File.ReadAllTextAsync(files[0], Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Single_file_keeps_input_order_even_in_parallel(bool envelope)
    {
        var pipeline = new Hl7Pipeline(new()
        {
            MaxDegreeOfParallelism = 8,
            Output = new()
            {
                Mode = OutputMode.SingleFile,
                Directory = Path.Combine(_dir.Path, "out"),
                SingleFileName = "all_{date}.hl7",
                UseBatchEnvelope = envelope,
            },
        });

        // Random delays make workers finish out of order.
        var result = await pipeline.RunAsync(Hl7Source.FromStrings(Messages(200)),
            async (m, ct) => await Task.Delay(Random.Shared.Next(0, 3), ct), Ct);

        Assert.NotNull(result.SingleFile);
        Assert.Matches(@"all_\d{8}\.hl7$", result.SingleFile);
        var back = await Hl7FileReader.ReadAsync(result.SingleFile!, cancellationToken: Ct);
        Assert.Equal(Enumerable.Range(1, 200).Select(i => $"MSG{i:D5}"), back.Select(m => m.ControlId));
        Assert.Equal(envelope, (await File.ReadAllTextAsync(result.SingleFile!, Ct)).EndsWith("BTS|200\rFTS|1\r", StringComparison.Ordinal));
        Assert.Single(_dir.Files("out"));
    }

    [Fact]
    public async Task Invalid_and_unparseable_messages_are_quarantined_without_patient_data_in_reports()
    {
        string quarantine = Path.Combine(_dir.Path, "quarantine");
        var rules = new Hl7RuleSet().ForMessageType("ADT").RequireField("PID-3").RequireSegment("PV1");
        var pipeline = new Hl7Pipeline(new()
        {
            Validation = new() { Level = ValidationLevel.Rules, RuleSet = rules, OnFailure = FailureAction.Quarantine, QuarantineDirectory = quarantine },
            Output = new() { Mode = OutputMode.FilePerMessage, Directory = Path.Combine(_dir.Path, "out") },
        });

        string noPv1 = TestData.Adt(2).Replace("PV1|1|I\r", "");
        var result = await pipeline.RunAsync(Hl7Source.FromStrings([TestData.Adt(1), noPv1, "this is not HL7"]), Ct);

        Assert.Equal([Hl7MessageStatus.Succeeded, Hl7MessageStatus.Quarantined, Hl7MessageStatus.Quarantined],
            result.Messages.Select(m => m.Status));
        Assert.Equal(Hl7ProcessingStage.ValidateBefore, result.Messages[1].Stage);
        Assert.Equal(Hl7ProcessingStage.Parse, result.Messages[2].Stage);
        Assert.Single(_dir.Files("out"));

        string[] q = _dir.Files("quarantine");
        Assert.Equal(4, q.Length); // message + .errors.txt for each
        Assert.Equal(noPv1, await File.ReadAllTextAsync(q.Single(f => f.EndsWith("memory_2.hl7", StringComparison.Ordinal)), Ct));
        string report = await File.ReadAllTextAsync(q.Single(f => f.EndsWith("memory_2.errors.txt", StringComparison.Ordinal)), Ct);
        Assert.Contains("SEGMENT_REQUIRED", report);
        Assert.DoesNotContain("PATIENT", report);
    }

    [Fact]
    public async Task Modification_can_break_validation()
    {
        var pipeline = new Hl7Pipeline(new() { Validation = new() { When = ValidationStage.AfterModify } });
        var result = await pipeline.RunAsync(Hl7Source.FromString(TestData.Adt(1)), m => m["MSH-10"] = "", Ct);

        var r = Assert.Single(result.Messages);
        Assert.Equal(Hl7MessageStatus.Invalid, r.Status);
        Assert.Equal(Hl7ProcessingStage.ValidateAfter, r.Stage);
    }

    [Fact]
    public async Task Errors_in_the_modification_are_reported_per_message()
    {
        var pipeline = new Hl7Pipeline(new() { MaxDegreeOfParallelism = 4 });
        var result = await pipeline.RunAsync(Hl7Source.FromStrings(Messages(10)), m =>
        {
            if (m.ControlId == "MSG00005") throw new InvalidOperationException("lookup failed");
        }, Ct);

        Assert.Equal(9, result.SucceededCount);
        var failed = Assert.Single(result.Messages, r => r.Status == Hl7MessageStatus.Failed);
        Assert.Equal(Hl7ProcessingStage.Modify, failed.Stage);
        Assert.Contains("InvalidOperationException", failed.Error);
        Assert.DoesNotContain("lookup failed", failed.Error); // exception text stays out of Error...
        Assert.Equal("lookup failed", failed.Exception!.Message); // ...but is available to your own code
    }

    [Fact]
    public async Task Stop_on_failure_ends_the_run_early()
    {
        var pipeline = new Hl7Pipeline(new() { Validation = new() { OnFailure = FailureAction.Stop } });
        var items = Messages(50).ToList();
        items[2] = items[2].Replace("|P|2.5.1", "||2.5.1"); // MSH-11 missing

        var result = await pipeline.RunAsync(Hl7Source.FromStrings(items), Ct);

        Assert.True(result.WasStopped);
        Assert.True(result.Total < 50);
        Assert.Equal(Hl7MessageStatus.Invalid, result.Messages[2].Status);
    }

    [Fact]
    public async Task Stopped_single_file_runs_leave_no_partial_file()
    {
        var pipeline = new Hl7Pipeline(new()
        {
            ContinueOnError = false,
            Output = new() { Mode = OutputMode.SingleFile, Directory = Path.Combine(_dir.Path, "out") },
        });
        var result = await pipeline.RunAsync(Hl7Source.FromStrings([TestData.Adt(1), "bad", TestData.Adt(3)]), Ct);

        Assert.True(result.WasStopped);
        Assert.Null(result.SingleFile);
        Assert.Empty(_dir.Files("out"));
    }

    [Fact]
    public async Task Output_files_are_transferred_to_every_destination()
    {
        var options = new Hl7ProcessingOptions
        {
            MaxDegreeOfParallelism = 4,
            Output = new() { Mode = OutputMode.FilePerMessage, Directory = Path.Combine(_dir.Path, "out") },
            Transfer = new() { Mode = TransferMode.Move },
        };
        options.Transfer.Destinations.Add(Path.Combine(_dir.Path, "server-b"));
        options.Transfer.Destinations.Add(Path.Combine(_dir.Path, "archive"));

        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings(Messages(20)), Ct);

        Assert.Equal(20, result.SucceededCount);
        Assert.All(result.Messages, r => Assert.Equal(2, r.Transfers.Count(t => t.Succeeded)));
        Assert.Equal(20, _dir.Files("server-b").Length);
        Assert.Equal(20, _dir.Files("archive").Length);
        Assert.Empty(_dir.Files("out")); // moved
    }

    [Fact]
    public async Task Single_file_is_transferred_after_it_is_complete()
    {
        var options = new Hl7ProcessingOptions
        {
            Output = new() { Mode = OutputMode.SingleFile, Directory = Path.Combine(_dir.Path, "out"), SingleFileName = "batch.hl7" },
        };
        options.Transfer.Destinations.Add(Path.Combine(_dir.Path, "dest"));

        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings(Messages(10)), Ct);

        var t = Assert.Single(result.SingleFileTransfers);
        Assert.True(t.Succeeded, t.Error);
        Assert.Equal(10, (await Hl7FileReader.ReadAsync(Path.Combine(_dir.Path, "dest", "batch.hl7"), cancellationToken: Ct)).Count);
    }

    [Fact]
    public async Task Failed_transfers_mark_the_message_failed()
    {
        string blocker = Path.Combine(_dir.Sub("x"), "file");
        await File.WriteAllTextAsync(blocker, "", Ct);
        var options = new Hl7ProcessingOptions
        {
            Output = new() { Mode = OutputMode.FilePerMessage, Directory = Path.Combine(_dir.Path, "out") },
            Transfer = new() { RetryCount = 0 },
        };
        options.Transfer.Destinations.Add(Path.Combine(blocker, "sub"));

        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromString(TestData.Adt(1)), Ct);

        var r = Assert.Single(result.Messages);
        Assert.Equal(Hl7MessageStatus.Failed, r.Status);
        Assert.Equal(Hl7ProcessingStage.Transfer, r.Stage);
        Assert.NotNull(r.OutputFile);
    }

    [Fact]
    public async Task Result_handlers_and_progress_see_every_message()
    {
        var handler = new RecordingHandler();
        var progress = new ConcurrentBag<Hl7Progress>();
        var options = new Hl7ProcessingOptions { MaxDegreeOfParallelism = 4, Progress = new SyncProgress(progress.Add) };
        options.ResultHandlers.Add(handler);

        await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([.. Messages(30), "bad"]), Ct);

        Assert.Equal(31, handler.Seen.Count);
        Assert.Contains(handler.Seen, s => s.StartsWith("Invalid", StringComparison.Ordinal));
        Assert.Equal(31, progress.Max(p => p.Processed));
    }

    [Fact]
    public async Task Handler_failures_are_recorded_not_thrown()
    {
        var options = new Hl7ProcessingOptions();
        options.ResultHandlers.Add(new ThrowingHandler());
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromString(TestData.Adt(1)), Ct);

        Assert.Equal(1, result.HandlerErrorCount);
        Assert.Equal("ThrowingHandler failed: InvalidOperationException", result.Messages[0].HandlerError);
        Assert.Equal("database down", result.Messages[0].HandlerException!.Message);
    }

    [Fact]
    public async Task Already_parsed_messages_are_modified_in_place()
    {
        var messages = Messages(3).Select(Hl7Message.Parse).ToList();
        await new Hl7Pipeline().RunAsync(Hl7Source.FromMessages(messages), m => m["PID-8"] = "U", Ct);
        Assert.All(messages, m => Assert.Equal("U", m["PID-8"]));
    }

    [Fact]
    public async Task Streams_and_async_sources_are_supported()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(string.Concat(Messages(3))));
        var source = Hl7Source.Combine(Hl7Source.FromStream(stream), Hl7Source.FromAsyncStrings(AsyncMessages()));

        var result = await new Hl7Pipeline().RunAsync(source, Ct);

        Assert.Equal(5, result.SucceededCount);
        Assert.Equal(["stream#1", "stream#2", "stream#3", "memory#1", "memory#2"], result.Messages.Select(m => m.SourceId));

        static async IAsyncEnumerable<string> AsyncMessages()
        {
            await Task.Yield();
            yield return TestData.Adt(10);
            yield return TestData.Adt(11);
        }
    }

    [Fact]
    public void Invalid_options_are_rejected_up_front()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Hl7Pipeline(new() { MaxDegreeOfParallelism = 0 }));
        Assert.Throws<InvalidOperationException>(() => new Hl7Pipeline(new() { Output = new() { Mode = OutputMode.SingleFile } }));
        Assert.Throws<InvalidOperationException>(() => new Hl7Pipeline(new() { Validation = new() { Level = ValidationLevel.Rules } }));
        Assert.Throws<InvalidOperationException>(() => new Hl7Pipeline(new() { Validation = new() { OnFailure = FailureAction.Quarantine } }));

        var options = new Hl7ProcessingOptions();
        options.Transfer.Destinations.Add("/tmp/x");
        Assert.Throws<InvalidOperationException>(() => new Hl7Pipeline(options));
    }

    private sealed class RecordingHandler : IHl7ResultHandler
    {
        public ConcurrentBag<string> Seen { get; } = [];

        public ValueTask OnMessageCompletedAsync(Hl7MessageResult result, Hl7Message? message, CancellationToken cancellationToken)
        {
            Seen.Add($"{result.Status}:{result.SourceId}");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingHandler : IHl7ResultHandler
    {
        public ValueTask OnMessageCompletedAsync(Hl7MessageResult result, Hl7Message? message, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("database down");
    }

    private sealed class SyncProgress(Action<Hl7Progress> report) : IProgress<Hl7Progress>
    {
        public void Report(Hl7Progress value) => report(value);
    }
}
