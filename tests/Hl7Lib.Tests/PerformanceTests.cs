using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Hl7Lib.Anonymization;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;
using Hl7Lib.Validation;

namespace Hl7Lib.Tests;

/// <summary>
/// Code that was rewritten to be faster still gives the same results, and does not fall back to being slow. Nothing here depends
/// on how fast the computer is: the tests count workers or allocated memory, or have a very wide margin.
/// </summary>
public sealed partial class PerformanceTests : IDisposable
{
    private const string Msh = "MSH|^~\\&|A|B|C|D|20260101120000||ADT^A01|M1|P|2.5.1\r";

    private readonly TempDir _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    // ----- Flushing on Windows -----

    [Fact]
    public async Task Quick_flushes_are_done_one_after_the_other()
    {
        var turns = new FlushTurns(new ManualClock()) { LongestWait = TimeSpan.FromMinutes(1) };
        int now = 0, most = 0, done = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                turns.Flush(() =>
                {
                    most = Math.Max(most, Interlocked.Increment(ref now));
                    done++; // no two at the same time, so none gets lost
                    Interlocked.Decrement(ref now);
                    return true;
                });
            }
        }, Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        Assert.Equal((1, 1600), (most, done));
    }

    [Fact]
    public async Task Slow_flushes_are_done_at_the_same_time()
    {
        var clock = new ManualClock();
        var turns = new FlushTurns(clock) { LongestWait = TimeSpan.FromMinutes(1) };
        bool Slow()
        {
            clock.Advance(FlushTurns.Quick * 2);
            return true;
        }
        for (int i = 0; i < FlushTurns.SlowInARow - 1; i++) turns.Flush(Slow);
        turns.Flush(() => true); // a quick one in between: the disk was only busy
        for (int i = 0; i < FlushTurns.SlowInARow - 1; i++) turns.Flush(Slow);
        Assert.False(turns.Flush(() => false)); // quick only because it failed, as a folder on a share does: that does not count
        Assert.False(turns.IsSlow);
        turns.Flush(Slow);
        Assert.True(turns.IsSlow);

        using var both = new Barrier(2);
        bool Meet() => both.SignalAndWait(TimeSpan.FromSeconds(30), Ct);
        bool[] met = await Task.WhenAll(Task.Run(() => turns.Flush(Meet), Ct), Task.Run(() => turns.Flush(Meet), Ct));
        Assert.DoesNotContain(false, met);

        clock.Advance(FlushTurns.TryAgainAfter);
        Assert.False(turns.IsSlow);
    }

    [Fact]
    public async Task A_flush_that_hangs_or_fails_does_not_hold_up_the_others()
    {
        var turns = new FlushTurns(TimeProvider.System);
        Assert.Throws<IOException>(() => turns.Flush(() => throw new IOException()));
        using var started = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var hanging = Task.Run(() => turns.Flush(() =>
        {
            started.Set();
            return goOn.Wait(TimeSpan.FromSeconds(30), Ct);
        }), Ct);
        started.Wait(Ct);
        Assert.True(turns.Flush(() => true));
        Assert.False(hanging.IsCompleted);
        goOn.Set();
        Assert.True(await hanging);
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _now);

        public void Advance(TimeSpan time) => Interlocked.Add(ref _now, time.Ticks);
    }

    // ----- Workers that wait -----

    /// <summary>More than .NET's thread pool has threads ready for.</summary>
    private static int ManyWorkers
    {
        get
        {
            ThreadPool.GetMinThreads(out int ready, out _);
            return ready + 60;
        }
    }

    [Fact]
    public async Task All_workers_can_wait_at_the_same_time()
    {
        // Every message waits until all of them have started. The thread pool adds one or two threads a second, so with those
        // alone this would take half a minute or more.
        int workers = ManyWorkers;
        using var started = new CountdownEvent(workers);
        var options = new Hl7ProcessingOptions { MaxDegreeOfParallelism = workers };
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings(Enumerable.Range(1, workers).Select(n => TestData.Adt(n))), m =>
        {
            started.Signal();
            if (!started.Wait(TimeSpan.FromSeconds(10), Ct)) throw new TimeoutException();
        }, Ct);
        Assert.Equal(workers, result.SucceededCount);
    }

    [Fact]
    public async Task All_transfers_can_wait_at_the_same_time()
    {
        int workers = ManyWorkers;
        for (int i = 0; i < workers; i++) File.WriteAllText(Path.Combine(_dir.Sub("in"), $"{i}.hl7"), Msh);
        using var destination = new WaitingDestination(workers);
        var report = await new Hl7FileTransfer(new() { MaxConcurrentTransfers = workers }).TransferFilesAsync(_dir.Files("in"), [destination], Ct);
        Assert.True(report.AllSucceeded, report.ToString());
    }

    private sealed class WaitingDestination(int transfers) : ITransferDestination
    {
        private readonly CountdownEvent _started = new(transfers);

        public string Name => "waiting";

        public Task<TransferResult> SendAsync(string sourceFile, string relativeFolder, CancellationToken cancellationToken)
        {
            _started.Signal();
            bool all = _started.Wait(TimeSpan.FromSeconds(10), cancellationToken);
            return Task.FromResult(new TransferResult(sourceFile, Name, all ? TransferStatus.Succeeded : TransferStatus.Failed));
        }

        public void Dispose() => _started.Dispose();
    }

    [Fact]
    public async Task An_error_and_the_callers_context_get_through_to_another_thread_and_back()
    {
        var caller = new AsyncLocal<string> { Value = "caller" };
        var options = new Hl7ProcessingOptions { MaxDegreeOfParallelism = ManyWorkers };
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromString(TestData.Adt(1)), _ => throw new InvalidOperationException(caller.Value), Ct);
        Assert.Equal("caller", Assert.IsType<InvalidOperationException>(Assert.Single(result.Messages).Exception).Message);
    }

    // ----- Reading a folder with several readers -----

    [Fact]
    public async Task A_folder_gives_the_same_messages_in_the_same_order_whatever_the_number_of_workers()
    {
        string root = _dir.Sub("in");
        _dir.Sub("in/sub");
        for (int i = 0; i < 60; i++)
        {
            string text = (i % 6) switch
            {
                0 => TestData.Adt(i) + TestData.Adt(1000 + i), // two messages
                1 => TestData.Adt(i) + "NTE|1||" + new string('x', 70_000 + i) + "\r", // not a small file
                2 => "no message " + i,
                3 => TestData.Adt(i) + "NTE|1||" + new string('x', 300_000) + "\r", // over the limit below
                _ => TestData.Adt(i),
            };
            File.WriteAllText(Path.Combine(root, i % 7 == 0 ? "sub" : "", $"{i:D2}.hl7"), text);
        }
        File.WriteAllText(Path.Combine(root, "05.hl7.0a1b2c3d.tmp"), TestData.Adt(1));
        File.WriteAllBytes(Path.Combine(root, "bad.hl7"), Encoding.Latin1.GetBytes(TestData.Adt(1).Replace("TEST", "É", StringComparison.Ordinal)));

        var source = Hl7Source.FromFolder(root, recursive: true, maxFileBytes: 200_000);
        var expected = new List<string>();
        await foreach (var item in source.ReadAsync(Ct)) expected.Add($"{item.Id}|{item.SourcePath}|{item.ReadError}|{item.RawText?.Length}");
        Assert.Equal(71, expected.Count);

        foreach (int workers in new[] { 1, 3, ManyWorkers })
        {
            var result = await new Hl7Pipeline(new() { MaxDegreeOfParallelism = workers }).RunAsync(source, Ct);
            Assert.Equal(expected.Select(e => string.Join('|', e.Split('|')[..2])), result.Messages.Select(m => $"{m.SourceId}|{m.SourcePath}"));
            Assert.Equal(expected.Count(e => e.Contains("larger than", StringComparison.Ordinal)), result.Messages.Count(m => m.Error?.Contains("larger than", StringComparison.Ordinal) == true));
            Assert.Equal(50, result.SucceededCount);
        }
    }

    [Fact]
    public async Task A_run_that_stops_early_leaves_no_file_open()
    {
        string root = _dir.Sub("in");
        for (int i = 0; i < 200; i++) File.WriteAllText(Path.Combine(root, $"{i:D3}.hl7"), i == 3 ? "no message" : TestData.Adt(i));
        var options = new Hl7ProcessingOptions { MaxDegreeOfParallelism = 16, ContinueOnError = false };
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromFolder(root), Ct);
        Assert.NotNull(result.StopReason);
        foreach (string file in _dir.Files("in")) new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task A_missing_folder_still_ends_the_run(int workers) =>
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            new Hl7Pipeline(new() { MaxDegreeOfParallelism = workers }).RunAsync(Hl7Source.FromFolder(Path.Combine(_dir.Path, "none")), Ct));

    // ----- Work that is not needed -----

    [Theory]
    [InlineData(ValidationStage.BeforeModify, false, 1)]
    [InlineData(ValidationStage.AfterModify, false, 1)]
    [InlineData(ValidationStage.Both, false, 1)]
    [InlineData(ValidationStage.BeforeModify, true, 1)]
    [InlineData(ValidationStage.AfterModify, true, 1)]
    [InlineData(ValidationStage.Both, true, 2)]
    public async Task A_message_that_is_not_modified_is_validated_once(ValidationStage stage, bool modify, int expected)
    {
        var validator = new Counter();
        var options = new Hl7ProcessingOptions();
        options.Validation.Validator = validator;
        options.Validation.When = stage;
        var source = Hl7Source.FromString(TestData.Adt(1));
        var result = modify ? await new Hl7Pipeline(options).RunAsync(source, m => m["MSH-5"] = "X", Ct) : await new Hl7Pipeline(options).RunAsync(source, Ct);
        Assert.Equal(expected, validator.Calls);
        Assert.Equal("Warning PID [CALL]: " + expected, Assert.Single(result.Messages).Validation!.ToString());
    }

    private sealed class Counter : IHl7Validator
    {
        public int Calls { get; private set; }

        public ValidationResult Validate(Hl7Message message) =>
            new([new ValidationIssue(ValidationSeverity.Warning, "PID", "CALL", (++Calls).ToString(CultureInfo.InvariantCulture))]);
    }

    // ----- Files of every size -----

    public static TheoryData<int> Sizes =>
        [0, 1, SafeRead.SmallFile - 1, SafeRead.SmallFile, SafeRead.SmallFile + 1, SafeRead.SmallFile + 2, (1 << 20) - 1, 1 << 20, (1 << 20) + 1, 3 << 20];

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Files_and_streams_of_every_size_are_read_whole_and_the_limit_is_exact(int size)
    {
        byte[] content = new byte[size];
        new Random(size).NextBytes(content);
        string path = Path.Combine(_dir.Path, "file");
        await File.WriteAllBytesAsync(path, content, Ct);

        Assert.Equal(content, await Read(() => SafeRead.Open(path), size));
        Assert.Equal(content, await Read(() => new MemoryStream(content), size));
        Assert.Equal(content, await Read(() => new Slow(content), size));
        if (size == 0) return;
        Assert.Null(await Read(() => SafeRead.Open(path), size - 1));
        Assert.Null(await Read(() => new MemoryStream(content), size - 1));
        Assert.Null(await Read(() => new Slow(content), size - 1));

        static async Task<byte[]?> Read(Func<Stream> open, long max)
        {
            await using var stream = open();
            return (await SafeRead.ReadBoundedAsync(stream, max, Ct))?.ToArray();
        }
    }

    /// <summary>Like a network stream: the length is not known, and each read gives a little.</summary>
    private sealed class Slow(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return Read(buffer.Span[..Math.Min(buffer.Length, 10_007)]);
        }
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Files_of_every_size_are_copied_whole(int size)
    {
        byte[] content = new byte[size];
        new Random(size).NextBytes(content);
        string path = Path.Combine(_dir.Sub("in"), "file.hl7");
        await File.WriteAllBytesAsync(path, content, Ct);
        var result = await new Hl7FileTransfer().TransferFileAsync(path, _dir.Sub("out"), Ct);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)), result.Sha256);
        Assert.Equal(content, await File.ReadAllBytesAsync(result.DestinationFile!, Ct));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task Handlers_of_a_combined_file_get_long_and_short_messages_back(int workers)
    {
        var texts = Enumerable.Range(0, 30).Select(i => TestData.Adt(i) + "NTE|1||" + new string('é', i % 3 == 0 ? 50_000 : i) + "\r").ToList();
        var handler = new Collector();
        var options = new Hl7ProcessingOptions { MaxDegreeOfParallelism = workers, RetainMessages = false };
        options.Output.Mode = OutputMode.SingleFile;
        options.Output.Directory = _dir.Path;
        options.ResultHandlers.Add(handler);
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings(texts), Ct);
        Assert.Equal(texts, handler.Messages.OrderBy(m => m.Key).Select(m => m.Value));
        Assert.Equal(texts, (await Hl7FileReader.ReadAsync(result.SingleFile!, cancellationToken: Ct)).Select(m => m.ToString()));
    }

    private sealed class Collector : IHl7ResultHandler
    {
        public System.Collections.Concurrent.ConcurrentDictionary<long, string?> Messages { get; } = new();

        public ValueTask OnMessageCompletedAsync(Hl7MessageResult result, Hl7Message? message, CancellationToken cancellationToken)
        {
            Messages[result.Index] = message?.ToString();
            return ValueTask.CompletedTask;
        }
    }

    // ----- Reading and changing messages -----

    [Fact]
    public void Segments_are_found_by_number_in_any_order_and_after_any_change()
    {
        var random = new Random(1);
        string[] names = ["OBX", "NTE", "PID", "MSH", "ZZZ"];
        for (int run = 0; run < 200; run++)
        {
            var message = Hl7Message.Parse(Msh + "PID|1\rOBX|1\rNTE|1\rOBX|2\r");
            string name = "OBX";
            int number = 1;
            for (int step = 0; step < 100; step++)
            {
                switch (random.Next(9))
                {
                    case 0: message.AddSegment($"{names[random.Next(3)]}|{step}"); break;
                    case 1: message.InsertSegment(random.Next(1, message.Segments.Count + 1), $"{names[random.Next(3)]}|{step}"); break;
                    case 2 when message.Segments.Count > 1: message.RemoveSegment(message.Segments[random.Next(1, message.Segments.Count)]); break;
                    case 3 when random.Next(8) == 0: message.RemoveSegments(names[random.Next(3)]); break;
                    case 4: (name, number) = (names[random.Next(5)], random.Next(-1, 5)); break;
                }
                var expected = number < 1 ? null : message.Segments.Where(s => s.Name == name).ElementAtOrDefault(number - 1);
                Assert.Same(expected, message.GetSegment(name, number));
                number++;
            }
        }
    }

    [Fact]
    public void A_change_gives_the_same_text_whether_or_not_the_segment_is_split_into_fields()
    {
        var random = new Random(4);
        int?[] numbers = [null, null, null, 1, 1, 2, 3, 5, 99, 100, 0, -1, 100_000];
        for (int run = 0; run < 20_000; run++)
        {
            string text = random.Next(4) == 0 ? "MSH|^~\\&" + (random.Next(5) == 0 ? "" : "|" + RandomText(random, ["|", "|", "A", "^", "~", "&", "é"], 12))
                : random.Next(5) == 0 ? "PID" : "OBX|" + RandomText(random, ["|", "|", "A", "^", "~", "&", "\\T\\", "\"\""], 20) + (random.Next(9) == 0 ? new string('x', 1000) : "");
            Hl7Segment whole = Hl7Segment.Parse(text, Hl7Encoding.Default), split = Hl7Segment.Parse(text, Hl7Encoding.Default);
            Assert.Equal(split.FieldCount, split.Fields.Count); // splits it
            for (int change = 0; change < 3; change++)
            {
                int field = numbers[random.Next(3, numbers.Length)]!.Value;
                int? repetition = numbers[random.Next(numbers.Length)], component = numbers[random.Next(numbers.Length)], sub = numbers[random.Next(numbers.Length)];
                string value = RandomText(random, ["b", "^", "&", "~", "|", "\r", "\\"], 3);
                bool plain = random.Next(2) == 0;
                Assert.Equal(Change(split), Change(whole));
                for (int f = 0; f < 7; f++) Assert.Equal(split.GetRawValue(f, component, component is null ? null : sub, repetition), whole.GetRawValue(f, component, component is null ? null : sub, repetition));

                string Change(Hl7Segment segment)
                {
                    try
                    {
                        if (plain) segment.SetValue(field, value, component, sub, repetition);
                        else segment.SetRawValue(field, value, component, sub, repetition);
                        return segment.ToString();
                    }
                    catch (Exception ex) when (ex is Hl7Exception or ArgumentException)
                    {
                        return ex.GetType().Name + ex.Message;
                    }
                }
            }
        }
    }

    [Fact]
    public void Changing_a_value_does_not_take_many_times_the_memory_of_the_message()
    {
        var message = Hl7Message.Parse(TestData.AdtA01);
        message["OBX-11"] = message["MSH-5"] = message["PID-5-1"] = "FIRST"; // the paths are remembered from here on
        message = Hl7Message.Parse(TestData.AdtA01);
        long before = GC.GetAllocatedBytesForCurrentThread();
        message["OBX-11"] = message["MSH-5"] = message["PID-5-1"] = "CHANGED";
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1500); // the three segments are about 600 bytes
        Assert.Contains("|CHANGED^JANE^Q|", message.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Reading_one_value_does_not_put_the_whole_field_together_again()
    {
        var message = Hl7Message.Parse(Msh + "PID|1||" + string.Join('~', Enumerable.Range(1, 5000).Select(i => $"ID{i}^A&B{i}^C")) + "\r");
        message["PID-3(7)-1"] = "CHANGED"; // splits the field into its parts
        Assert.Equal("CHANGED", message["PID-3(7)-1"]);
        Assert.Equal("B4999", message["PID-3(4999)-2-2"]);
        Assert.Equal("ID4999^A&B4999^C", message["PID-3(4999)"]);
        Assert.Equal("A&B4999", message["PID-3(4999)-2"]);
        Assert.Equal("", message["PID-3(5001)-1"]);
        Assert.Equal("", message["PID-3(4999)-4"]);
        Assert.Equal("", message["PID-3(4999)-2-3"]);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) _ = message["PID-3(4999)-1"];
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000); // the field itself is about 160,000 bytes
    }

    [Theory]
    [InlineData("\r", "")]
    [InlineData("\n", "")]
    [InlineData("\r\n", "")]
    [InlineData("\r\r", "")]
    [InlineData("\r", "\x1C\r")]
    [InlineData("\r", "\x1C\r\x0B")]
    [InlineData("\r\n", "\x1C\r\n\x0B")]
    public void Messages_are_split_the_same_whatever_ends_their_lines(string lineEnd, string afterMessage)
    {
        string[] first = ["MSH|^~\\&|A|B|C|D|1||ADT^A01|M1|P|2.5.1", "PID|1||12345"], second = ["MSH|^~\\&|A|B|C|D|1||ADT^A01|M2|P|2.5.1"];
        foreach (string envelope in new[] { "", "FHS|^~\\&|A" + lineEnd + "BHS|^~\\&|A" + lineEnd })
        foreach (bool complete in new[] { true, false })
        {
            string text = envelope + string.Join(lineEnd, first) + lineEnd + afterMessage + string.Join(lineEnd, second) + (complete ? lineEnd : "");
            Assert.Equal([string.Join('\r', first) + "\r", string.Join('\r', second) + "\r"], Hl7BatchSplitter.Split(text));
            Assert.Equal(["M1", "M2"], Hl7Parser.ParseMany(text).Select(m => m.ControlId));
        }
    }

    // ----- Hand-written checks against the regular expressions they replaced -----

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9]{2})(\[(\d+)\])?[-.](\d+)(\((\d+)\))?([-.](\d+))?([-.](\d+))?$", RegexOptions.ECMAScript)]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"^([0-9]{4})(([0-9]{2})(([0-9]{2})(([0-9]{2})(([0-9]{2})(([0-9]{2})(\.[0-9]{1,4})?)?)?)?)?)?([+-](0[0-9]|1[0-4])[0-5][0-9])?\z")]
    private static partial Regex DatePattern();

    private static string RandomText(Random random, string[] pieces, int most) =>
        string.Concat(Enumerable.Range(0, random.Next(most + 1)).Select(_ => pieces[random.Next(pieces.Length)]));

    [Fact]
    public void Paths_are_read_as_before()
    {
        var random = new Random(2);
        int valid = 0;
        for (int i = 0; i < 50_000; i++)
        {
            string path = RandomText(random, ["PID", "obx", "Z12", "1AB", " PV1"], 1) + RandomText(random, ["[2]", "[007]", "[0]", "[100000]", "[", "x"], 1)
                + RandomText(random, ["-1", ".25", "-99999", "-0", "-100000", "-", "3"], 2) + RandomText(random, ["(3)", "(0)", "(2", "()"], 1)
                + RandomText(random, ["-1", ".25", "-007", "-0", ".", " ", "\n"], 3);
            var match = PathPattern().Match(path.Trim());
            bool expected = match.Success && new[] { 3, 4, 6, 8, 10 }.All(g => !match.Groups[g].Success || (int.TryParse(match.Groups[g].Value, out int n) && n is >= 1 and <= Hl7Path.MaxIndex));
            Assert.True(expected == Hl7Path.TryParse(path, out var result), path);
            if (!expected) continue;
            valid++;
            Assert.Equal(match.Groups[1].Value.ToUpperInvariant(), result.SegmentName);
            Assert.Equal([Number(3) ?? 1, Number(4), Number(6), Number(8), Number(10)], new[] { result.SegmentOccurrence, result.Field, result.Repetition, result.Component, result.SubComponent });

            int? Number(int group) => match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : null;
        }
        Assert.InRange(valid, 500, 50_000);
    }

    [Fact]
    public void Dates_are_checked_as_before()
    {
        var random = new Random(3);
        int valid = 0;
        for (int i = 0; i < 100_000; i++)
        {
            string date = RandomText(random, ["2024", "1900", "0000", "x"], 1) + RandomText(random, ["01", "02", "12", "29", "30", "31", "23", "24", "59", "60", "00", "7"], 5)
                + RandomText(random, [".1", ".1234", ".12345", "."], 1) + RandomText(random, ["+0100", "-1459", "+1500", "+0060", "+01", "Z", "\n"], 1);
            var match = DatePattern().Match(date);
            bool expected = match.Success && Part(1) >= 1 && Part(3) is >= 1 and <= 12 && Part(5) >= 1 && Part(5) <= DateTime.DaysInMonth(Part(1), Part(3))
                && Part(7, 0) <= 23 && Part(9, 0) <= 59 && Part(11, 0) <= 59;
            Assert.True(expected == Hl7DateTime.IsValid(date), date);
            if (expected) valid++;

            int Part(int group, int missing = 1) => match.Groups[group].Success ? int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : missing;
        }
        Assert.InRange(valid, 5000, 100_000);
    }

    // ----- Anonymising -----

    /// <summary>With a saved key, a patient must keep the same pseudonym in the next version of this library.</summary>
    [Theory]
    [InlineData("1", "1", "19800301")]
    [InlineData("12345", "44915", "19800304")]
    [InlineData("AB-0123456789", "ZF-1686481590", "19800522")]
    [InlineData("abcDEF0123456789abcDEF01", "zbjFEW3209514891erkRXE27", "19780825")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ", "HWMVFLDRALZVTJUGNLBVQKGWGF", "19800519")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZA", "ZPZSJUWPZJILLUWJTENIZQUHHCQ", "19781110")]
    [InlineData("00000000000000000000000000000000000000000000000001", "14508645968821286369380681506583056242551466967967", "19780430")]
    [InlineData("ÉMILE-1", "X6622A0391E630FD040E72ABF", "19790808")]
    public void Pseudonyms_and_shifted_dates_stay_the_same_for_a_key(string id, string pseudonym, string birthDate)
    {
        var anonymizer = new Hl7Anonymizer(new() { Key = [.. Enumerable.Range(0, 32).Select(i => (byte)i)] });
        for (int i = 0; i < 2; i++)
        {
            var message = Hl7Message.Parse($"{Msh}PID|1||{id}||FICTIONAL^PAT||19800229|F\r");
            anonymizer.Anonymize(message, Ct);
            Assert.Equal((pseudonym, "MARLOWE", birthDate), (message["PID-3"], message["PID-5-1"], message["PID-7"]));
        }
    }

    [Fact]
    public async Task One_anonymiser_can_be_used_by_several_workers()
    {
        var anonymizer = new Hl7Anonymizer(new() { Key = [.. Enumerable.Range(0, 32).Select(i => (byte)i)] });
        var texts = Enumerable.Range(1, 400).Select(n => TestData.Adt(n)).ToList();
        var expected = texts.Select(t => anonymizer.Anonymize(t)).ToList();
        var result = await new Hl7Pipeline(new() { MaxDegreeOfParallelism = 8 }).RunAsync(Hl7Source.FromStrings(texts), m => anonymizer.Anonymize(m, Ct), Ct);
        Assert.Equal(expected, result.Messages.Select(m => m.Message!.ToString()));
    }
}
