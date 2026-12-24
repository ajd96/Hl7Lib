# Hl7Lib

A lightweight HL7 v2 library for .NET 11, on Windows and Linux. It can:

- parse and modify HL7 v2 messages
- validate them
- write `.hl7` files, one per message or one combined file
- process large batches in parallel
- copy or move the finished files to local or network folders
- keep an audit trail with no patient data, make anonymised test data, and delete files past their retention period

An optional package reads messages from Microsoft SQL Server and writes results back to it.

It runs on x64 and ARM64 processors: see [Supported systems](#supported-systems).

| Project | What it is |
|---|---|
| `src/Hl7Lib` | The library. No third-party dependencies. |
| `src/Hl7Lib.SqlServer` | Optional SQL Server source and write-back (uses `Microsoft.Data.SqlClient`). |
| `tests/Hl7Lib.Tests` | 829 unit, integration and security regression tests (xUnit v3). |
| `tests/Hl7Lib.SqlServer.Tests` | SQL Server integration tests. They run when `HL7LIB_SQL_CONNECTION` is set. |
| `samples/Hl7Lib.Sample` | A runnable walkthrough of every feature. |
| `benchmarks/Hl7Lib.Benchmarks` | Measures the effect of parallelism. |

## Supported systems

The same packages work everywhere: there is nothing to choose or install per system beyond .NET 11 itself. Microsoft lists
[the systems that .NET 11 supports](https://github.com/dotnet/core/blob/main/release-notes/11.0/supported-os.md). These have been tested with every test here:

| System | x64 | ARM64 |
|---|---|---|
| Windows 11 | Not tested on an Intel or AMD computer; the x64 build of .NET was tested on ARM, where Windows emulates it | Yes |
| Windows Server 2025, 2022 | Yes | .NET 11 doesn't support it |
| Ubuntu 24.04, Debian 13 | Yes | Yes |
| Red Hat Enterprise Linux 10, 9 and 8, AlmaLinux 10, Rocky Linux 10, Oracle Linux 10 | Yes | Yes |
| Fedora 44, openSUSE Leap 16.0, Amazon Linux 2023, Azure Linux 3.0 | Yes | Yes |
| Alpine 3.24 | Yes | Yes |
| Arch Linux, openSUSE Tumbleweed | Yes | No |

- The Linux distributions other than Ubuntu were tested in containers, which use the kernel of the computer they run on.
- 32-bit systems are not tested.
- **SQL Server on Alpine:** `Hl7Lib.SqlServer` needs ICU. Microsoft's small Alpine images leave it out, and connecting then fails with "Globalization Invariant Mode is not supported". Add it: `apk add icu-libs icu-data-full` and set `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false`. `Hl7Lib` itself works without it.
- **SQL Server and ARM:** SQL Server itself has no ARM version, but an ARM computer can connect to one elsewhere. On Linux ARM, `Hl7Lib.SqlServer` was tested against Azure SQL Edge, a retired product with the same engine, and not against SQL Server on another computer. LocalDB runs emulated on Windows 11 on ARM; from an ARM build of .NET, connect to its pipe name (`SqlLocalDB info <instance>` shows it), not to `(localdb)\<instance>`.

## Build and test

You need the .NET 11 SDK.

```bash
dotnet build Hl7Lib.slnx
```

```bash
dotnet test --project tests/Hl7Lib.Tests
```

```bash
dotnet run --project samples/Hl7Lib.Sample
```

To run the SQL Server tests, point them at an empty test database (Docker works well):

```bash
export HL7LIB_SQL_CONNECTION="Server=localhost,1433;Database=Hl7Test;User Id=sa;Password=...;Encrypt=true;TrustServerCertificate=true"
```

```bash
dotnet test --project tests/Hl7Lib.SqlServer.Tests
```

Before a release, run the release check. It restores from the lock files only, builds in Release, fails on any
known-vulnerable package, runs every test, scans for committed secrets and writes a CycloneDX SBOM (software bill
of materials) per package to `artifacts/sbom/`. It runs locally.

```bash
./build/release-check.sh
```

```powershell
./build/release-check.ps1
```

To test on Windows without a Windows computer, start the **Windows tests** workflow by hand from the repository's
Actions tab. It runs the release check on Windows Server 2025 and 2022 and on Windows 11 (ARM), with SQL Server LocalDB
and a test share, and on the servers with deduplicated files. The **Linux ARM tests** workflow does the same on Linux
ARM, with other distributions too. Both use GitHub's standard machines (free while the repository is public). Nothing
else runs on GitHub.

To test on other Linux distributions, in containers (needs Docker):

```bash
./build/linux-distros.sh
```

On Linux, run the tests as an ordinary user and as root: each skips a few tests that only the other can run. The tests
that use a network share, or a disk with another file system, run when `HL7LIB_MOUNT_PATH` is set; `LinuxTests.cs`
describes what they need.

## How it fits together

```
 Sources                     Hl7Pipeline (per message, optionally in parallel)        Output              Transfer
 ─────────────               ─────────────────────────────────────────────────        ──────────          ─────────────────
 Strings / messages   ──►   Parse → Validate → Modify (your code) → Validate   ──►   One file each  ──►  Local folders
 Streams / async lists                     │                                         or one combined     \\server\share
 Files / folders                           └─ invalid ─► quarantine folder           file (FHS/BHS)      /mnt/...
 SQL Server                                                                                              + SQL write-back
```

| Folder | Main types |
|---|---|
| `Model/` | `Hl7Message`, `Hl7Segment`, `Hl7Field`, `Hl7Repetition`, `Hl7Component` |
| `Encoding/` | `Hl7Encoding`: the delimiters declared in MSH-1/MSH-2, plus escaping (`\F\ \S\ \T\ \R\ \E\ \Xhh\`); `Hl7Charset`: the MSH-18 character set |
| `Parsing/` | `Hl7Parser`, `Hl7BatchSplitter`, `Hl7Path` |
| `Validation/` | `StructuralValidator`, `Hl7RuleSet`, `ValidationResult` |
| `Sources/` | `Hl7Source` factory methods, `IHl7Source` |
| `Output/` | `Hl7FileWriter`, `Hl7FileReader`, `OutputOptions`, `FileNamingStrategy` |
| `Transfer/` | `Hl7FileTransfer`, `FileSystemDestination`, `ITransferDestination`, `NetworkShareConnection` |
| `Processing/` | `Hl7Pipeline`, `Hl7ProcessingOptions`, `Hl7ProcessingResult` |
| `Audit/` | `IHl7AuditSink`, `Hl7AuditEvent`, `JsonLinesAuditSink`, `CallbackAuditSink` |
| `Anonymization/` | `Hl7Anonymizer`, `Hl7AnonymizerOptions`, `AnonymizeRule` |
| `Retention/` | `Hl7RetentionCleaner`, `RetentionOptions`, `RetentionReport` |

## Editing messages

```csharp
var msg = Hl7Message.Parse(text);          // accepts CR, LF or CRLF; strips MLLP framing

string family = msg["PID-5-1"];            // or msg.GetValue("PID.5.1")
msg["MSH-5"] = "NEW_RECEIVER";
msg.SetValue("PID-5-1", "O'BRIEN|SMITH");  // delimiters escaped for you -> O'BRIEN\F\SMITH
msg.SetValue("PID-3(2)-1", "NHS123");      // repetition 2 of PID-3
msg["OBX[2]-5"] = "140";                   // the 2nd OBX segment
msg.SetValueInAll("OBX-11", "F");          // every OBX
msg.SetRawValue("PID-5", "SMITH^JOHN");    // already-encoded text

msg.AddSegment("NTE|1||Comment");
msg.InsertSegmentAfter("PID", "PD1|||Practice");
msg.RemoveSegments("NK1");

string hl7 = msg.ToString();               // segments end with \r, as the standard requires
```

**Path syntax:** `SEG[occurrence]-field(repetition)-component-subcomponent`.
- All numbers are 1-based, and `-` or `.` can be used as separators.
- MSH numbering follows the standard: MSH-1 is the field separator and MSH-2 is the encoding characters.

**Reading values:**
- Values come back as plain text, with escape sequences decoded.
- Formatting sequences such as `\.br\` and `\H\` stay in the text, and setting that text keeps them, so you can read, change and set a value safely. Text that happens to contain one (the folder `\H\` in a path, say) is read by receivers as formatting. Local `\Z..\` sequences are escaped when set: use `GetRawValue` and `SetRawValue` for those.
- If the addressed item still has parts (e.g. the whole of `PID-5`), its encoded text is returned instead.
- A missing segment or field reads as an empty string. Setting a value on a missing segment throws `Hl7PathException`.

**Round-tripping:** parsing is lazy. Segments and fields are only split up when you read or change them, so anything you don't touch is written back byte-for-byte.

**Thread safety:** an `Hl7Message` isn't thread-safe, even for reads, because of the lazy parsing. The pipeline gives each message to exactly one worker, so you don't need to do anything there.

## Validation

There are three levels:

| Level | Checks |
|---|---|
| **Structural** (default) | The message starts with MSH; segment IDs are valid; MSH-9, MSH-10, MSH-11 and MSH-12 are present; MSH-7 is a valid date; MSH-9 holds only letters, digits and underscores; the version is a known HL7 v2 version. |
| **Rules** | Structural checks plus your own `Hl7RuleSet` (see below). |
| **Full conformance** | Not built in. Plug any validator in through `IHl7Validator`, e.g. a wrapper around NHapi. |

```csharp
var rules = new Hl7RuleSet()
    .ForAllMessages().RequireField("PID-3")
    .ForMessageType("ADT^A01")                 // or "ADT" for any trigger, "*^A01", or "*"
        .RequireSegment("PV1")
        .SegmentOrder("MSH", "EVN", "PID", "PV1")
        .AllowedValues("PID-8", "M", "F", "O", "U")
        .MaxLength("PID-5-1", 50)
        .IsDateTime("PID-7")
        .Matches("PID-3-1", @"^\d+$", "must be numeric")
        .Custom("PV1", m => m["PV1-2"] == "I" && m["PV1-3"] == "" ? "Inpatients need a location." : null);

ValidationResult result = rules.Validate(msg);
```

**How the rules work:**
- A message lists at most 25 problems, plus the first of each kind; `MORE_ISSUES` then says how many more there are.
- Setting `Validation.RuleSet` in the pipeline is enough to run the rules. Combining it with `Level = Structural` is refused, because the rules would silently not run.
- `ForMessageType` ignores upper and lower case, and the third part of `ADT^A01^ADT_A01`. A type that could never match, such as `ADT_A01`, throws an `ArgumentException`.
- `Level = None` turns all validation off, including a custom `Validator`.
- A path that names a segment number (`OBX[1]-11`) checks that one only; `OBX-11` checks them all.
- If you set a custom `Validation.Validator` as well as a `RuleSet`, both run.
- `RequireField` needs real content: `^^^`, spaces and the HL7 delete marker `""` count as missing, and so does a message without the segment. For optional segments, use `RequireField("OBX-11", onlyIfSegmentPresent: true)`.
- The other field rules check a value only where there is one: an empty field and the delete marker `""` pass them. Add `RequireField` if there must be a value.
- A path that names a component but no repetition (`PID-3-1`) checks every repetition. `RequireField` is satisfied if one of them has a value.

Each issue has a severity, a location (e.g. `OBX[2]-11`) and a rule code. Issue text never includes field values, so reports and logs don't expose patient data.

## Writing `.hl7` files

```csharp
await Hl7FileWriter.WriteAsync(msg, @"D:\HL7\Out\MSG00001.hl7");
await Hl7FileWriter.WriteManyAsync(messages, @"D:\HL7\Out\batch.hl7",
    envelope: new BatchEnvelopeOptions { SendingApplication = "HL7LIB" });   // FHS/BHS ... BTS/FTS
var back = await Hl7FileReader.ReadAsync(@"D:\HL7\Out\batch.hl7");
```

**How files are written:**
- In the character set the message declares in MSH-18 (UTF-8 without a byte-order mark if it declares none), so the file matches what the message says it is. `TextEncoding` overrides this. The segment terminator is configurable.
- On Linux, new files are `0640` (owner read/write, group read) and new folders `0750`, so other local accounts can't read patient data. Set `Permissions = FilePermissions.OperatingSystemDefault` to use the OS defaults instead. Windows applies the folder's access control list.
- Each file is written to `name.hl7.xxxxxxxx.tmp`, flushed to disk, then renamed. A system watching the folder never sees half a file.
- If a file already exists, the default (`OverwritePolicy.Rename`) writes `name_1.hl7`; after 99 of those, the suffix is random. `Overwrite`, `Skip` and `Fail` are also available.
- File names are cleaned so they're valid on Windows and Linux. A leading dot becomes `_`, because Linux hides such files and folder reads and transfers skip hidden files.

### Character sets

Files, streams and `varbinary` columns are decoded with the character set in each message's MSH-18: ASCII, UTF-8,
ISO 8859-1 to 8859-9 and 8859-15, GB 18030, Big5, KS X 1001 and Windows-1252. Without one, UTF-8 is assumed.

- Conversions are strict. Text that doesn't fit is reported as a failed message; characters are never replaced with `?` or `�`, which would corrupt names.
- Japanese text using ISO 2022 escape sequences (`ISO IR87`) is reported as failed unless you pass the encoding, e.g. `iso-2022-jp`, for reading and as `TextEncoding` for writing. A message holding such sequences fails to write without `TextEncoding`, because the file could not be read back. An ESC character in a value you set is written as `\X1B\`, and reads back like that.
- If a sender uses Latin-1 but leaves MSH-18 empty, pass the encoding: `Hl7Source.FromFolder(path, encoding: Encoding.Latin1)`.
- To convert messages, set MSH-18 in your change, e.g. `msg["MSH-18"] = "UNICODE UTF-8"`. Output follows it, also for characters that the message writes as bytes (`\XFC\`).

## Processing many messages (the pipeline)

```csharp
var options = new Hl7ProcessingOptions
{
    MaxDegreeOfParallelism = Environment.ProcessorCount,   // default 1
    Validation = new()
    {
        Level = ValidationLevel.Rules, RuleSet = rules,
        When = ValidationStage.Both,                       // before and after your changes
        OnFailure = FailureAction.Quarantine,              // or Skip / Stop
        QuarantineDirectory = @"D:\HL7\Quarantine",
    },
    Output = new()
    {
        Mode = OutputMode.FilePerMessage,                  // or SingleFile / None (results stay in memory)
        Directory = @"D:\HL7\Out",
        FileNaming = FileNamingStrategy.ByControlId,       // BySourceName, ByMessageTypeAndTimestamp, Custom(...)
    },
    Transfer = new() { Mode = TransferMode.Copy, VerifyChecksum = true, RetryCount = 3 },
};
options.Transfer.Destinations.Add(@"\\SERVER-B\Inbound\HL7");
options.Transfer.Destinations.Add("/mnt/archive/hl7");

var result = await new Hl7Pipeline(options).RunAsync(
    Hl7Source.FromFolder(@"D:\HL7\In", "*.hl7", recursive: true),
    msg => msg["MSH-5"] = "NEW_RECEIVER",
    cancellationToken);

Console.WriteLine(result);   // "501 messages in 0.28s: 500 succeeded, 1 quarantined, ..."
```

**Input sources:**
- From memory: `FromString`, `FromStrings`, `FromMessages` (already-parsed messages, modified in place), `FromAsyncStrings`, `FromStream`.
- From disk: `FromFile`, `FromFolder`. Folder sources skip hidden files and symbolic links (pass `followSymbolicLinks: true` to follow links). Files that Windows stores in a special way (Data Deduplication, OneDrive, Azure File Sync) are read like any other.
- Inputs larger than 100 MB (`Hl7Source.DefaultMaxInputBytes`, adjustable per source) and unreadable files are reported as failed items rather than read, and the run carries on.
- Each input can hold up to 250,000 messages, and each message up to 99,999 segments and 1 million delimiters.
- A message that can't be read (an invalid byte for its character set, or stray lines outside any message) fails on its own; the other messages in the same file are still processed. `Hl7FileReader` is stricter: it throws if any part of the file can't be read.
- If a batch trailer (BTS-1, FTS-1) gives another total than what is there, the messages are processed and the difference is reported as one more, failed item. `Hl7FileReader` and `ParseMany` throw. A batch cut off before its trailer can't be noticed. A complete batch without messages gives no items, and no error.
- A folder that can't be read stops the run with an exception; a sub-folder that can't be read is reported as a failed item.
- **Files that are still being written** are refused on Windows and, where Linux can tell, on Linux. It can on the usual local disks (ext4, XFS, Btrfs, ZFS, F2FS, NTFS, exFAT, FAT), but not on network shares, for files owned by another account (unless you run as root), or when the sender closes the file between writes. There, have senders write under another name and rename, or pass `minFileAge: TimeSpan.FromMinutes(1)` to leave recent files for the next run. Where Linux can tell, a file that a sender writes over while it is being read is read again.
- With `recursive`, keep the output and quarantine folders outside the input folder, or the next run reads them too.
- Several sources in sequence: `Combine`.
- A string or file holding several messages, or a FHS/BHS batch, is split into separate messages. Joined files may each start with a byte-order mark. A line of free text that only starts like a segment (`BTS guideline: ...`, after a line break the sender didn't escape) doesn't end a message: the message fails, instead of losing the rest of its text.

**Output modes:**
- `FilePerMessage`: one `.hl7` file for each message.
- `SingleFile`: one combined file, optionally wrapped in FHS/BHS batch segments. Messages are written in input order even in parallel runs. If a run stops early, no partial file is left behind, and a run without a good message writes no file, unless you use the envelope. Messages are reported (results, handlers such as SQL write-back, audit) only once the file is complete and transferred; if that fails, they are all reported as failed. With result handlers and `RetainMessages = false`, processed messages wait in a private temporary file beside the output, not in memory.
- `None`: no files are written. Processed messages come back in `result.SucceededMessages`.

**Results:**
- Each message gets its own outcome, in input order: status, failing stage, validation issues, output file and transfer results.
- A message that fails to parse, fails validation, or throws in your code doesn't stop the run, unless you choose `FailureAction.Stop` or `ContinueOnError = false`. A timeout in your code counts as that message failing.
- With `Transfer.OverwritePolicy = Skip`, a message whose file was already at a destination is reported as `Skipped`, not succeeded, because that destination did not receive it.
- When a run stops early, messages already being processed are finished and reported. Only your `CancellationToken` cancels them.

**Result handlers** receive the processed message. It is null when your changes were not completed (the message failed the first validation, or your code threw), so original data is never stored as processed. `Message` in the results does hold the message then.

**Async changes:** if your change calls a database or API, pass `async (msg, ct) => { ... }`.

## Copying files between servers (Windows, Linux)

```csharp
var transfer = new Hl7FileTransfer(new TransferOptions
{
    Mode = TransferMode.Copy,            // Move deletes the source once every destination has it
    VerifyChecksum = true,               // SHA-256 of the copy is compared with the source
    RetryCount = 3,                      // retries brief network drops, waiting longer each time
    MaxConcurrentTransfers = 4,
    OverwritePolicy = OverwritePolicy.Fail,
});

await transfer.TransferFileAsync(@"\\SERVER-A\HL7\Completed\ADT_0001.hl7", @"\\SERVER-B\Inbound\HL7");
await transfer.TransferFilesAsync(files, [@"\\SERVER-B\Inbound\HL7", @"\\SERVER-C\Archive"]);
await transfer.TransferFolderAsync(@"\\SERVER-A\HL7\Completed", [@"\\SERVER-B\Inbound\HL7"], "*.hl7", recursive: true);
```

**When Move deletes the source:** only after every destination has received the file. The source is kept if any destination failed or skipped it, if it changed during the copy, or if the destination is the folder it is already in. With `Overwrite`, two source files with the same name don't replace each other: the second is reported as failed.

**What it supports:**
- Local folders, Windows UNC shares (`\\server\share\...`), and shares mounted on Linux (`/mnt/...`).
- Each copy is written as a `.tmp` file and renamed when complete. In-progress `.tmp` files are ignored as sources.
- A file is reported as delivered only when it, and its name, are on the disk, so a power cut right after that does not undo it. A network share or disk that keeps writes in its own memory can still lose them.
- If a share renames or deletes a file but its answer gets lost, the library checks what happened instead of delivering the file twice.
- Sub-folders are recreated at the destination. A destination inside the source folder is left out of what is sent.
- Files that are still being written: as for folder sources above, with `MinFileAge`. This matters most with `Move`.
- On Windows, a virus scanner, backup or search index can hold a new file open for a moment. The library waits for it, for up to about a second, also when it writes its own output.
- A sub-folder that can't be read is reported as failed. `AllSucceeded` is false if anything failed or was skipped.
- Copies are dated when they arrive. `PreserveTimestamps = true` keeps the original date, but don't use it for folders cleaned by the retention clean-up, which goes by that date.

**Which account connects to a share:**
- **Recommended:** run the app as a domain service account that has read access on the source share and write access on the destination share. No password is stored anywhere.
- **Windows only, a specific account:** give the destination a credential, or connect explicitly. Load the password from a secrets store, never from code.

  ```csharp
  var cred = new NetworkShareCredential(@"DOMAIN\svc-hl7", passwordFromVault);
  options.Transfer.Destinations.Add(new TransferDestination(@"\\SERVER-B\Inbound\HL7", cred));

  using var source = NetworkShareConnection.Connect(@"\\SERVER-A\HL7", credA);   // for reading
  ```

  Windows allows one account per server per session. If you see error 1219, another connection to that server is using a different account. The password can't be read back from `NetworkShareCredential`, so loggers and serialisers can't write it out.
- **Linux:** .NET can't log in to SMB shares itself. Mount the share with the OS (`mount -t cifs`, `/etc/fstab`) and use the mounted path.
- **Network:** SMB (TCP 445) must be open between the servers.

**Other destinations:** implement `ITransferDestination` (e.g. SFTP or cloud storage) and pass it to `TransferFilesAsync`.

## SQL Server (`Hl7Lib.SqlServer`)

```csharp
var source = Hl7Source.FromSqlServer(new SqlSourceOptions
{
    ConnectionString = config["Hl7Db"],    // e.g. Integrated Security=true;Encrypt=true
    Query = "SELECT MessageId, MessageText FROM dbo.Hl7Messages WHERE Status = @status ORDER BY MessageId",
    Parameters = { ["@status"] = "Pending" },
    IdColumn = "MessageId",
    MessageColumn = "MessageText",          // nvarchar/varchar/text, or varbinary
});

options.ResultHandlers.Add(new SqlServerWriteBack(new SqlWriteBackOptions
{
    ConnectionString = config["Hl7Db"],
    Command = "UPDATE dbo.Hl7Messages SET Status = @status, Processed = @message, Error = @error, " +
              "ProcessedAt = @processedAt WHERE MessageId = @id",
}));

var result = await new Hl7Pipeline(options).RunAsync(source, msg => msg["MSH-5"] = "NEW_RECEIVER");
```

**Reading:**
- Rows are streamed one at a time, so large tables don't fill memory.
- Queries take parameters only; never build the SQL text from user input.
- When a run stops early, a query that only reads is cancelled. One that may change data, such as a claim or a stored procedure, runs to the end, so that its changes are kept.
- Line endings stored in the database (often `\n` or `\r\n`) are converted to `\r`.
- Store messages in `nvarchar` columns, or `varbinary`. In a `varchar` column without a UTF-8 collation, SQL Server replaces characters that the column can't hold (`Ż` becomes `Z` or `?`) without an error.

- Two workers running the same `SELECT` will process the same rows. If that can happen, claim rows as you read them:

  ```csharp
  ReadAllRowsFirst = true,   // finishes the claim before processing starts
  Query = """
      UPDATE TOP (500) dbo.Hl7Messages WITH (ROWLOCK, READPAST, UPDLOCK) SET Status = 'Processing'
      OUTPUT inserted.MessageId, inserted.MessageText WHERE Status = 'Pending'
      """,
  ```

  If a worker crashes, its rows stay as `Processing`; reset old ones with a scheduled query.

**Writing back:**
- Write-back runs after each message. It can use `@id`, `@status` (Processed / Invalid / Quarantined / Failed / Skipped), `@message`, `@error`, `@outputFile` and `@processedAt`. `@message` is NULL when your changes were not completed.
- `@error` never includes the text of exceptions thrown by your modification code or by SQL Server, only their type, because such text can quote patient data. The full exceptions are on `Exception` and `HandlerException` in the results, for your own logging.
- Messages longer than `MaxMessageLength` (default 100 million characters) are reported as failed without being read into memory.
- An update that changes no rows is reported in `HandlerError`, because the message would be processed again next time. Set `RequireRowChange = false` if that is normal. It can't be detected under `SET NOCOUNT ON`.
- `@id` is text. Binary keys arrive as `0x0A1B…`: compare with `CONVERT(varbinary(8), @id, 1)`. Dates are in ISO 8601 with the full precision of the column, and numbers are written like `12.34` whatever the computer's language. Keys of type `hierarchyid` or `sql_variant` need a `CAST` in the query and the update.
- Use `OnlyFor` to limit which outcomes update the database.
- If write-back blocks against the query that is still reading the same table, set `ReadAllRowsFirst = true`, or enable `READ_COMMITTED_SNAPSHOT` on the database.

**Accounts:** use one that can only read the source table, plus update rights where write-back needs them.

## Parallelism: measured results

`dotnet run -c Release --project benchmarks/Hl7Lib.Benchmarks -- --quick` on a 4-core Linux cloud machine (best of 3):

| Workload | Messages | 1 worker | 4 workers | 16 workers |
|---|---|---|---|---|
| Parse + edit in memory | 500 | 25 ms | 10 ms (2.6×) | 13 ms (1.8×) |
| Parse + edit in memory | 5,000 | 164 ms | 67 ms (2.5×) | 68 ms (2.4×) |
| Parse + edit + write one file each (local disk) | 500 | 631 ms | 131 ms (4.8×) | 104 ms (6.0×) |
| Parse + edit + write one file each (local disk) | 5,000 | 6,940 ms | 2,143 ms (3.2×) | 2,086 ms (3.3×) |
| Parse + edit + 2 ms lookup per message (e.g. database) | 500 | 2,021 ms | 511 ms (4.0×) | 127 ms (15.9×) |

**What this means:**
- **500 messages of plain editing** take well under a second however you run them, so parallelism hardly matters.
- **Writing files** is about 3 times faster with 4 workers. Each file is flushed to disk for safety, and that is the limit. It depends a lot on the disk.
- **Slow per-message work** (database lookups, API calls, network shares) is where parallelism really pays off. Speed-up rises almost in line with the number of workers, even beyond the number of cores, because workers spend their time waiting. A folder is read by as many workers too, so many small files on a slow share don't hold up the rest.
- **Suggested settings:**
  - Start with `Environment.ProcessorCount` for CPU or disk work.
  - Use a higher number when the per-message work waits on another system, but keep it within what that system can handle.
  - Use `Transfer.MaxConcurrentTransfers` to protect network shares.
  - On Windows, small files are flushed one after the other where a flush takes less than a millisecond, because Windows is much slower when several arrive at once. On a disk that takes longer, and on most shares, the workers flush at the same time.
  - On a share mounted on Linux, more workers help little when all files go to one folder, because Linux creates and renames the files in a folder one at a time. Spread them over sub-folders if that is too slow.

Your numbers will differ; run the benchmark on the target server. The full BenchmarkDotNet suite runs without `--quick`.

## Audit trail

Set `Audit` to record who processed which message, where each file went and what was deleted. Events hold input file
paths, message control IDs (MSH-10), message types, statuses, validation rule codes, file paths and SHA-256 hashes;
they never hold field values or exception text, which can quote patient data.

```csharp
using var audit = new JsonLinesAuditSink(@"D:\HL7\Audit");   // audit-20261217.jsonl, one JSON object per line

var options = new Hl7ProcessingOptions { Audit = audit, /* ... */ };
var result = await new Hl7Pipeline(options).RunAsync(source);
// result.RunId links every event of this run; result.AuditFailures counts events that could not be written.
```

```json
{"timestamp":"2026-12-17T10:15:02.1234567Z","type":"MessageProcessed","runId":"3f2a…","host":"HL7-APP01","account":"HOSP\\svc-hl7","outcome":"Invalid","sourceId":"adt_0042.hl7","controlId":"MSG00042","messageType":"ADT^A01","stage":"ValidateBefore","issueCodes":["REQUIRED"]}
```

| Event | When |
|---|---|
| `RunStarted`, `RunCompleted` | Start and end of a pipeline run; the end carries counts per status |
| `MessageProcessed` | Each message, whatever its outcome, with its output or quarantine file |
| `FileTransferred` | Each file and destination, with the SHA-256 hash and number of attempts (`TransferOptions.Audit` for standalone transfers) |
| `SourceFileDeleted` | A Move transfer deleting its source |
| `RetentionDelete` | The retention clean-up deleting (or failing to delete) a file |

- Each file has one writer, also on a mounted network share. If several processes share the folder, the others write `audit-20261217_2.jsonl`, `_3` and so on, and so does an account that may not write to the first one's file. Collect `audit-*.jsonl`.
- To read a log while it is being written: on Windows, open it with `FileShare.ReadWrite`. On Linux, use tools such as `tail` or a log shipper; .NET programs there can't open it until the writer closes it.
- Log rotation is safe: on Linux a log that is moved, deleted or emptied while in use is started again; Windows does not allow that until the writer closes it.
- Every run ends with `RunCompleted`, with the outcome `Completed`, `Stopped`, `Cancelled` or `Failed`.
- A failing sink never stops processing. Check `AuditFailures` and alert on it.
- To send events to your logging system instead, use `new CallbackAuditSink(e => logger.LogInformation("{Audit}", e.ToJson()))`.
- `SourceId` is the input file name and `SourcePath` its full path. If your feeds name files after patients, those names will appear.
- Protect the audit log from the service that writes it: give the service append-only rights to the folder, or
  forward events to a central log store, so a compromised service cannot rewrite its own history.

## Test-data anonymiser

`Hl7Anonymizer` turns real messages into realistic test data. It works from an allow list: only fields with a rule
are kept, and each is replaced, moved or checked as below. Every other field and segment is removed.

```csharp
var anonymizer = new Hl7Anonymizer(new Hl7AnonymizerOptions { Key = key });   // key: 32+ secret bytes
await new Hl7Pipeline(options).RunAsync(Hl7Source.FromFolder(@"D:\HL7\LiveSample"), anonymizer.Anonymize);
```

| Data | What happens |
|---|---|
| Identifiers (PID-2/3/4/18/19/21, MRG, visit, order and message control numbers) | Same-shape pseudonym, e.g. `12345` → `80417`, `C123` → `K905`. Two identifiers never share a pseudonym; spaces around one and its case make no difference. Assigning authority and type code kept |
| Names (patient, mother, alias, next of kin, guarantor, insured) | Fictional surname and given name; title (MRS) and name type kept; the rest removed |
| Staff (attending, ordering, entered by...) | ID and name pseudonymised; title kept |
| Clinical dates (admission, observation, death...) | Moved by up to a year, by a different amount for each patient, so the intervals between them stay true; precision and time of day kept. Invalid dates removed |
| Message times (MSH-7, EVN-2, PID-33) | Moved by a separate amount for each patient, so knowing when a message was sent doesn't reveal the clinical dates. They no longer line up with the clinical dates |
| Dates of birth | Moved with the clinical dates, then up to a year earlier, by an amount that also depends on the date, so a relative's date of birth doesn't reveal the patient's. Ages come out up to a year too high |
| Addresses | Fictional street and town; UK and US postcodes cut to their area (`LS1 1AA` → `LS1`), others removed; country kept |
| Phone numbers, emails | Digits pseudonymised, format kept; emails become `user…@example.invalid` |
| Codes (OBX-3, DG1-3, PV1-2...) | Code and coding system kept if they look like codes; descriptions and original text removed. Dates (`3-MAR-1980`, `12/3/1980`), UK National Insurance numbers and values with 8 or more digits, whatever the punctuation between them, are removed as likely personal, except OIDs, UUIDs, and SNOMED CT, dm+d and NDC codes sent with their coding system |
| Results (`OBX-5`) | By the type in OBX-2: numbers and codes kept (numbers with 8 or more whole digits are removed, as they are more likely IDs); names, identifiers, dates, addresses and phone numbers as above; text and unknown types `[REDACTED]`; embedded documents removed |
| Comments (`NTE-3`) | `[REDACTED]` |
| Everything else, including all Z segments | Removed |

- **Same key, same pseudonym.** With a fixed `Key`, `MRN 12345` becomes the same value in every message and run,
  so merges and follow-up messages still link up. Store the key like a password: with it, someone can turn
  pseudonyms back into real identifiers. Without a key, each `Hl7Anonymizer` uses a random one.
- **Leave `DateShiftDays` unset.** A fixed number moves every patient's dates by the same amount, so one known date
  reveals all the others. `GetDateShiftDays(patientId)` returns the offset used for a patient (from the
  PID-3 ID that sorts first, whatever order they are sent in). A patient sent with different sets of IDs can still get
  different offsets.
- **Clinical dates can still be guessed** by someone who knows when an event happened, e.g. that a patient was admitted
  the day the message was sent. That reveals the patient's other clinical dates, but the date of birth only to within a year.
- **Exact ages:** if your tests need them, add `new AnonymizeRule("PID", 7, AnonymizeAction.Date)`. The date of birth
  then moves with the clinical dates, and can be worked out from any one of them.
- **Damaged headers:** a message whose header cannot be right (for example, MSH-12 is not a version number, or MSH-18 ends in `PID`) is refused with an `Hl7Exception`, and so is one with two segments on one line. When the line break after the header is lost, the patient's fields end up in header fields.
- **Limit:** a message with more than 20,000 different identifiers and phone numbers is refused with an `Hl7Exception`, because
  replacing them takes time and only a hostile message has so many. To be able to cancel, use `Anonymize(message, cancellationToken)`.
- **File names:** `FileNamingStrategy.BySourceName` gives the output the name of the input file, and the default does so for a message without a control ID. If input files are named after patients, use `ByMessageTypeAndTimestamp` or `Custom`.
- **Keep more** by adding rules, including for your Z segments: `new AnonymizeRule("ZPI", 2, AnonymizeAction.Code)`.
  Only the fields you list are kept. `RedactTextObservations = false` keeps text results; check they are safe first.
- **Change the rules** with `options.Rules.Add(new AnonymizeRule("PID", 7, AnonymizeAction.Keep))`; the last rule
  for a field wins. `Hl7Anonymizer.DefaultRules` lists the defaults.
- **It is best-effort, not certified de-identification.** A name typed into a code field with no spaces looks like a
  code, very short identifiers have few possible pseudonyms, and an unusual mix of results, ward and dates can point
  to a person. Review a sample of the output before it leaves a controlled
  environment, and follow your information governance rules.

## Retention clean-up

`Hl7RetentionCleaner` deletes HL7 files older than your retention period. Run it on a schedule (Task Scheduler,
cron, or a hosted service).

```csharp
var report = new Hl7RetentionCleaner(new RetentionOptions
{
    Directory = @"D:\HL7\Archive",
    MaxAge = TimeSpan.FromDays(90),
    Recursive = true,
    DryRun = true,          // try first: lists what would be deleted
    Audit = audit,
}).Run();
Console.WriteLine(report);  // Would delete 1,204 file(s), 18,233,901 bytes; 0 failed.
```

- Only `*.hl7` and quarantine reports (`*.errors.txt`) are deleted by default; change `Patterns` to suit. Patterns that match almost anything (`*`, `*.*`, `?*`) are refused.
- Age is the file's last-modified date. Copies made by this library are dated when they arrive, unless `PreserveTimestamps` is on. A file dated more than a day in the future is kept and listed under `Failures`, because its age isn't known.
- A folder that can't be read throws; a sub-folder that can't be read is listed under `Failures`.
- Leftover temporary files from this library (`name.hl7.1a2b3c4d.tmp`) older than a day are removed too.
- Symbolic links, junctions, hidden and system files are skipped and never followed. A drive or filesystem root
  is refused, and `MaxAge` must be at least an hour.
- `DeleteEmptyFolders = true` tidies up date-based sub-folders.
- Deleting a file does not overwrite its data. Keep patient data on encrypted volumes (BitLocker, LUKS)
  so deleted files cannot be recovered from the disk.

## Security

A security review covered dependencies, the .NET runtime patch level, Microsoft's security analysers and hands-on attack checks. The library defends against these by default; `SecurityTests.cs`, `HardeningTests.cs`, `FuzzRegressionTests.cs`, `HuntRegressionTests.cs` and `CharsetTests.cs` in `tests/Hl7Lib.Tests` check them.

| Risk | Protection |
|---|---|
| Path traversal through message values used as file names (e.g. MSH-10 = `../../x`) | File names are cleaned of `/ \ : * ? " < > \|`, control characters and invisible Unicode characters (such as right-to-left override), and of Windows device names |
| HL7 segment injection (a value containing a line break and a fake segment) | Values are escaped on set; raw values and new segments containing line breaks or higher-level delimiters are rejected |
| A value ending a message early on a network link (MLLP framing characters `0x0B` and `0x1C`) | Escaped on set, rejected in raw values and new segments, and never written at the end of a segment |
| SQL injection | Queries and updates take parameters only |
| Patient data readable by other local accounts | New files `0640`, folders `0750` on Linux |
| Half-written or swapped files | Exclusive creation, temp file, then a rename that the operating system refuses if the name is taken, also when two programs write at the same moment. Exception: a few Linux file systems and shares that offer neither such a rename nor hard links |
| Losing the only copy of a file | Move deletes a source only after every destination has received it; success is reported only when the file is in place and written to the disk |
| Two patients' messages read as one | A message starts at each `MSH` after an MLLP framing character, also when its sender leaves out the line break between messages |
| Corrupted names from the wrong character set | Strict conversion using MSH-18; text that does not fit fails the message |
| A bad message, a buggy rule or a slow pattern stopping a whole batch | Each is reported as a failed message; a pattern rule gets 1 second per message, and patterns run on .NET's linear-time engine where it supports them |
| Memory exhaustion | 100 MB input limit; limits on messages, segments and delimiters; values are read without splitting the whole message; at most 25 problems (and the first of each kind) are listed per message; single-file runs stay within a small window of the oldest unfinished message |
| Files pulled in through planted symbolic links | Links skipped in folder sources and folder transfers by default, and not followed even if a folder is swapped for one meanwhile, also when the retention clean-up deletes; named pipes and devices are refused |
| False lines in logs through line breaks in file names | `ToString()` of results, source items and stop reasons is always one line; audit events are JSON |
| Patient data in error text | Library messages never include field values; exception text from your code is kept out of `Error` and `@error`; `ToString()` of a result or source item leaves the message out |
| Repeated message IDs overwriting each other | Within a run, a repeated file name gets a random suffix, whatever the overwrite policy |
| Control characters from `\Xhh\` escapes (NUL, ESC...) | Left encoded; only CR, LF, tab and the two MLLP framing characters are decoded |
| Typos or hostile paths such as `PID-5000000` | Path numbers are limited to 99,999 |

### Supply chain

| Protection | Where |
|---|---|
| One place for package versions (Central Package Management), including transitive dependencies | `Directory.Packages.props` |
| Lock files with exact versions and content hashes; release builds refuse anything that differs | `packages.lock.json` in each project; `RestoreLockedMode` when `ContinuousIntegrationBuild=true` |
| Packages come only from nuget.org (no dependency confusion with a private feed) | `nuget.config`: `<clear/>` and `packageSourceMapping` |
| Every package must be signed by nuget.org | `nuget.config`: `signatureValidationMode=require` and `trustedSigners` |
| Build warns on any known vulnerability, including in transitive packages | `NuGetAudit` (mode `all`, level `low`) in `Directory.Build.props` |
| Software bill of materials | CycloneDX tool pinned in `.config/dotnet-tools.json`; written by the release check |

To update a package, change its version in `Directory.Packages.props`, then run `dotnet restore --force-evaluate`
and commit the changed lock files.

### Your environment

**What you still need to provide:** HL7 v2 itself has no encryption or authentication, so protection in transit and at rest comes from the environment:
- Enable SMB encryption on shares (`Set-SmbShare -EncryptData $true`).
- Use encrypted SQL connections. Use `TrustServerCertificate=true` only for test servers.
- Restrict who can write to input folders and destination shares. The SHA-256 check detects corruption in transit, not tampering by someone who can write to the destination.
- Load SQL `Query`/`Command` text and share passwords from trusted configuration or a secrets store, never from message content or user input.
- Keep `NetworkShareConnection` lifetimes short: Windows makes the connection available to everything running under the same account. Access does not end the moment you close it: Windows keeps the sign-in until the share has been idle for a while (about 15 seconds in our tests), and any use of the share in that time extends it.
- Keep the .NET runtime patched (monthly Patch Tuesday updates).

## Known limits

- **No network transport (MLLP):** this library works with messages and files, not live connections.
- **No full HL7 conformance checking:** there are no per-version message structures or code tables. Use `IHl7Validator` to plug one in.
- **Shares on Linux** must be mounted by the OS before use.
- **Windows and Linux only.** macOS is not supported: reading files there throws `PlatformNotSupportedException`.
- **Windows shares are tested on one computer only:** signing in to a share, copying and moving were tested with a share and local accounts on the same machine. Test copying between two servers, and signing in with a domain account, on your own Windows servers before production use.
- **Linux shares are tested on one computer only:** copying and moving were tested on Ubuntu 24.04, x64 and ARM64, with an encrypted SMB 3.1.1 share that the same machine served (Samba) and mounted. Test with your own file server before production use.
