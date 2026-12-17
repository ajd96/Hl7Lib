// Hl7Lib walkthrough. Run with:  dotnet run --project samples/Hl7Lib.Sample
// Everything is written under a temporary folder, which is printed at the end.
using Hl7Lib;
using Hl7Lib.Anonymization;
using Hl7Lib.Audit;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Retention;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;
using Hl7Lib.Validation;

string root = Path.Combine(Path.GetTempPath(), "hl7lib-sample", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
string inbox = Directory.CreateDirectory(Path.Combine(root, "in")).FullName;

// Fictional data for demonstration only.
static string Adt(int n) =>
    $"MSH|^~\\&|PAS|HOSP|EPR|HOSP|20261217101500||ADT^A01|MSG{n:D5}|P|2.5.1\r" +
    $"EVN|A01|20261217101500\r" +
    $"PID|1||{10000 + n}^^^HOSP^MR||PATIENT^TEST{n}||19800101|F\r" +
    $"PV1|1|I|WARD{n % 5}\r";

// 1. Parse, read and modify one message -------------------------------------------------------
var message = Hl7Message.Parse(Adt(1));
Console.WriteLine($"1. Type {message.MessageType}, control ID {message.ControlId}, family name {message["PID-5-1"]}");

message["MSH-5"] = "NEW_RECEIVER";             // set by path
message.SetValue("PID-5-1", "O'BRIEN|SMITH");  // delimiters are escaped automatically
message.SetValue("PID-3(2)-1", "NHS123");      // add a second identifier (repetition 2)
message.SetValue("PID-3(2)-5", "NH");
message.AddSegment("NTE|1||Added by Hl7Lib");
Console.WriteLine(message.ToString("\n"));

// 2. Write it to a .hl7 file -------------------------------------------------------------------
string? file = await Hl7FileWriter.WriteAsync(message, Path.Combine(root, "single", "MSG00001.hl7"));
Console.WriteLine($"2. Wrote {file}");

// 3. Validate ---------------------------------------------------------------------------------
var rules = new Hl7RuleSet()
    .ForMessageType("ADT^A01")
        .RequireSegment("PV1")
        .RequireField("PID-3")
        .AllowedValues("PID-8", "M", "F", "O", "U")
        .IsDateTime("PID-7");
Console.WriteLine($"3. Validation: {rules.Validate(message)}");

// 4. Process a folder of 500 messages in parallel into one file per message, then copy them on ---
for (int i = 1; i <= 500; i++) await File.WriteAllTextAsync(Path.Combine(inbox, $"adt_{i:D4}.hl7"), Adt(i));
await File.WriteAllTextAsync(Path.Combine(inbox, "broken.hl7"), Adt(999).Replace("|P|2.5.1", "||2.5.1")); // MSH-11 missing

var options = new Hl7ProcessingOptions
{
    MaxDegreeOfParallelism = Environment.ProcessorCount,
    Validation = new()
    {
        Level = ValidationLevel.Rules,
        RuleSet = rules,
        OnFailure = FailureAction.Quarantine,
        QuarantineDirectory = Path.Combine(root, "quarantine"),
    },
    Output = new() { Mode = OutputMode.FilePerMessage, Directory = Path.Combine(root, "out") },
    Transfer = new() { Mode = TransferMode.Copy, VerifyChecksum = true },
};
// A local folder here; in production e.g. @"\\SERVER-B\Inbound\HL7" or "/mnt/hl7".
options.Transfer.Destinations.Add(Path.Combine(root, "server-b-inbound"));

var result = await new Hl7Pipeline(options).RunAsync(
    Hl7Source.FromFolder(inbox),
    m => m["MSH-5"] = "NEW_RECEIVER");
Console.WriteLine($"4. {result}");
foreach (var bad in result.Messages.Where(m => !m.Succeeded))
    Console.WriteLine($"   {bad.SourceId}: {bad.Status} at {bad.Stage} -> {bad.OutputFile}");

// 5. The same messages from memory, into a single batch file -------------------------------------
var single = await new Hl7Pipeline(new()
{
    MaxDegreeOfParallelism = 4,
    Output = new()
    {
        Mode = OutputMode.SingleFile,
        Directory = Path.Combine(root, "batch"),
        UseBatchEnvelope = true,
        BatchEnvelope = new() { SendingApplication = "HL7LIB" },
    },
}).RunAsync(Hl7Source.FromStrings(Enumerable.Range(1, 500).Select(Adt)), m => m["PV1-3-1"] = "WARD9");
Console.WriteLine($"5. {single} -> {single.SingleFile}");

// 6. Copy finished files between servers (local folders stand in for \\SERVER-A and \\SERVER-B) ----
var transfer = new Hl7FileTransfer(new TransferOptions { OverwritePolicy = OverwritePolicy.Overwrite });
var report = await transfer.TransferFolderAsync(Path.Combine(root, "out"), [Path.Combine(root, "server-c")]);
Console.WriteLine($"6. {report}");

// 7. Anonymised test data, with an audit trail -------------------------------------------------
using (var audit = new JsonLinesAuditSink(Path.Combine(root, "audit")))
{
    var anonymizer = new Hl7Anonymizer(new Hl7AnonymizerOptions { Key = Hl7Anonymizer.CreateKey() });
    var anonymised = await new Hl7Pipeline(new()
    {
        Audit = audit,
        Output = new() { Mode = OutputMode.FilePerMessage, Directory = Path.Combine(root, "test-data") },
    }).RunAsync(Hl7Source.FromStrings([Adt(1)]), anonymizer.Anonymize);
    Console.WriteLine($"7. {anonymised}, audit run {anonymised.RunId}");
    Console.WriteLine($"   before: {Adt(1).Split('\r').First(l => l.StartsWith("PID", StringComparison.Ordinal))}");
    Console.WriteLine($"   after:  {anonymised.Messages[0].Message!.GetSegment("PID")}");
}

// 8. Retention clean-up (dry run: files here are new, so nothing is old enough) -----------------
var retention = new Hl7RetentionCleaner(new RetentionOptions
{
    Directory = Path.Combine(root, "out"),
    MaxAge = TimeSpan.FromDays(90),
    DryRun = true,
}).Run();
Console.WriteLine($"8. {retention}");

Console.WriteLine($"\nOutput folder: {root}");
