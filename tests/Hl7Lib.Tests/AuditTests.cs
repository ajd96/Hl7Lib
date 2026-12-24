using System.Collections.Concurrent;
using System.Text.Json;
using Hl7Lib.Audit;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;
using Hl7Lib.Validation;

namespace Hl7Lib.Tests;

public sealed class AuditTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ListSink : IHl7AuditSink
    {
        public ConcurrentQueue<Hl7AuditEvent> Events { get; } = new();
        public void Write(Hl7AuditEvent auditEvent) => Events.Enqueue(auditEvent);
    }

    private sealed class ThrowingSink : IHl7AuditSink
    {
        public void Write(Hl7AuditEvent auditEvent) => throw new IOException("audit disk full");
    }

    private sealed class CancellingHandler(CancellationTokenSource stop) : IHl7ResultHandler
    {
        public ValueTask OnMessageCompletedAsync(Hl7MessageResult result, Hl7Message? message, CancellationToken cancellationToken)
        {
            stop.Cancel();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_run_cancelled_after_the_combined_file_was_written_names_that_file()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var sink = new ListSink();
        var options = new Hl7ProcessingOptions { Audit = sink };
        options.Output.Mode = OutputMode.SingleFile;
        options.Output.Directory = _dir.Sub("out");
        options.ResultHandlers.Add(new CancellingHandler(stop));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Hl7Pipeline(options).RunAsync(
            Hl7Source.FromString("MSH|^~\\&|A|B|C|D|20260101||ADT^A01|1|P|2.5.1\r"), stop.Token));

        var ended = sink.Events.Single(e => e.Type == Hl7AuditEventType.RunCompleted);
        Assert.Equal(("Cancelled", _dir.Files("out").Single()), (ended.Outcome, ended.File));
    }

    [Fact]
    public void Clean_up_events_look_the_same_in_every_culture()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        string file = Path.Combine(_dir.Path, "old.hl7");
        File.WriteAllText(file, "x");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-5));
        var sink = new ListSink();
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE") { NumberFormat = { NumberDecimalSeparator = "," } };
            new Hl7Lib.Retention.Hl7RetentionCleaner(new() { Directory = _dir.Path, MaxAge = TimeSpan.FromDays(1), Audit = sink }).Run(Ct);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
        Assert.EndsWith("ageDays=5.0", sink.Events.Single(e => e.File == file).Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pipeline_records_start_each_message_transfers_and_summary()
    {
        var sink = new ListSink();
        var options = new Hl7ProcessingOptions
        {
            MaxDegreeOfParallelism = 4,
            Audit = sink,
            Output = new() { Mode = OutputMode.FilePerMessage, Directory = _dir.Sub("out") },
        };
        options.Transfer.Destinations.Add(Path.Combine(_dir.Path, "dest"));

        var result = await new Hl7Pipeline(options).RunAsync(
            Hl7Source.FromStrings([TestData.Adt(1), TestData.Adt(2), "garbage"]), Ct);

        var events = sink.Events.ToList();
        Assert.Equal(Hl7AuditEventType.RunStarted, events[0].Type);
        Assert.Equal(Hl7AuditEventType.RunCompleted, events[^1].Type);
        Assert.All(events, e => Assert.Equal(result.RunId, e.RunId));
        Assert.Equal(0, result.AuditFailures);

        var messages = events.Where(e => e.Type == Hl7AuditEventType.MessageProcessed).ToList();
        Assert.Equal(3, messages.Count);
        var ok = messages.Single(e => e.ControlId == "MSG00001");
        Assert.Equal("Succeeded", ok.Outcome);
        Assert.Equal("ADT^A01", ok.MessageType);
        Assert.NotNull(ok.File);
        var bad = messages.Single(e => e.Outcome == "Invalid");
        Assert.Contains("PARSE", bad.IssueCodes!);

        var transfers = events.Where(e => e.Type == Hl7AuditEventType.FileTransferred).ToList();
        Assert.Equal(2, transfers.Count);
        Assert.All(transfers, t => Assert.Equal(64, t.Sha256!.Length));

        Assert.Equal(2, events[^1].Counts!["Succeeded"]);
        Assert.Equal(1, events[^1].Counts!["Invalid"]);
    }

    [Fact]
    public async Task Audit_never_contains_patient_field_values()
    {
        var sink = new ListSink();
        Hl7RuleSet rules = new Hl7RuleSet().ForMessageType("ADT").RequireField("PID-30").Matches("PID-5.1", "^[0-9]+$");
        var options = new Hl7ProcessingOptions
        {
            Audit = sink,
            Validation = new() { Level = ValidationLevel.Rules, RuleSet = rules, OnFailure = FailureAction.Quarantine, QuarantineDirectory = _dir.Sub("q") },
            Output = new() { Directory = _dir.Sub("out") },
        };

        // Run 1: validation fails and the message is quarantined. Run 2: the modification throws.
        var quarantined = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.AdtA01]), Ct);
        options.Validation = new() { Level = ValidationLevel.None };
        var failed = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.AdtA01]),
            m => throw new InvalidOperationException("boom DOE JANE"), Ct);
        Assert.Equal(1, quarantined.QuarantinedCount);
        Assert.Equal(1, failed.FailedCount);

        // Without what differs each time (the date, the run and the name of the test's folder), which can hold the same digits by chance.
        string all = string.Join("\n", sink.Events.Select(e => (e with { Timestamp = default, RunId = null }).ToJson()))
            .Replace(Path.GetFileName(_dir.Path), string.Empty, StringComparison.Ordinal);
        foreach (string phi in new[] { "DOE", "JANE", "12345", "67890", "19800101", "MAIN ST", "LS1 1AA", "boom" })
            Assert.DoesNotContain(phi, all, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MSG00001", all); // the control ID is recorded, so the message can be traced
        Assert.Contains("InvalidOperationException", all);
    }

    [Fact]
    public async Task A_failing_sink_is_counted_and_never_stops_the_run()
    {
        var options = new Hl7ProcessingOptions { Audit = new ThrowingSink(), Output = new() { Directory = _dir.Sub("out") } };

        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.Adt(1), TestData.Adt(2)]), Ct);

        Assert.Equal(2, result.SucceededCount);
        Assert.Equal(4, result.AuditFailures); // start, two messages, summary
    }

    [Fact]
    public async Task Json_lines_sink_appends_one_valid_json_object_per_line()
    {
        string auditDir = Path.Combine(_dir.Path, "audit");
        using (var sink = new JsonLinesAuditSink(auditDir))
        {
            var options = new Hl7ProcessingOptions { MaxDegreeOfParallelism = 8, Audit = sink, Output = new() { Directory = _dir.Sub("out") } };
            await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings(Enumerable.Range(1, 50).Select(i => TestData.Adt(i))), Ct);
            await new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings([TestData.Adt(99)]), Ct);
        }

        string file = Assert.Single(Directory.GetFiles(auditDir, "audit-*.jsonl"));
        Assert.Matches(@"audit-\d{8}\.jsonl$", file);
        string[] lines = File.ReadAllLines(file);
        Assert.Equal(52 + 3, lines.Length); // 2 runs: 2 starts, 2 summaries, 51 messages
        foreach (string line in lines)
        {
            using var doc = JsonDocument.Parse(line);
            Assert.True(doc.RootElement.TryGetProperty("timestamp", out _));
            Assert.True(doc.RootElement.TryGetProperty("type", out _));
        }
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(file));
    }

    [Fact]
    public void Json_escapes_control_characters_and_quotes()
    {
        var e = new Hl7AuditEvent { Type = Hl7AuditEventType.MessageProcessed, SourceId = "a\"b\nc\u202Ed" };
        string json = e.ToJson();

        Assert.DoesNotContain('\n', json);
        Assert.Equal("a\"b\nc\u202Ed", JsonElement.Parse(json).GetProperty("sourceId").GetString());
    }

    [Fact]
    public async Task Move_transfers_record_the_copy_and_the_source_deletion()
    {
        var sink = new ListSink();
        string src = Path.Combine(_dir.Sub("src"), "a.hl7");
        await File.WriteAllTextAsync(src, TestData.AdtA01, Ct);

        var report = await new Hl7FileTransfer(new TransferOptions { Mode = TransferMode.Move, Audit = sink })
            .TransferFilesAsync([src], [Path.Combine(_dir.Path, "d1"), Path.Combine(_dir.Path, "d2")], Ct);

        Assert.True(report.AllSucceeded);
        var events = sink.Events.ToList();
        Assert.Equal(2, events.Count(e => e.Type == Hl7AuditEventType.FileTransferred && e.Outcome == "Succeeded"));
        var deleted = Assert.Single(events, e => e.Type == Hl7AuditEventType.SourceFileDeleted);
        Assert.Equal(src, deleted.File);
        Assert.All(events, e => Assert.Equal(report.RunId, e.RunId));
    }

    [Fact]
    public void Callback_sink_forwards_events()
    {
        var seen = new List<string>();
        IHl7AuditSink sink = new CallbackAuditSink(e => seen.Add(e.ToJson()));
        sink.Write(new Hl7AuditEvent { Type = Hl7AuditEventType.RunStarted });
        Assert.Contains("\"type\":\"RunStarted\"", Assert.Single(seen));
    }
}
