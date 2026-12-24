using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Hl7Lib.Audit;
using Hl7Lib.Output;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;
using Hl7Lib.Validation;

namespace Hl7Lib.Processing;

/// <summary>
/// Reads messages from a source, then for each one: parse → validate → modify → validate → write → transfer.
/// Messages can be processed in parallel (<see cref="Hl7ProcessingOptions.MaxDegreeOfParallelism"/>); each message
/// is handled by exactly one worker, and results are always returned in input order.
/// </summary>
public sealed class Hl7Pipeline
{
    private readonly Hl7ProcessingOptions _options;

    public Hl7Pipeline(Hl7ProcessingOptions? options = null)
    {
        _options = options ?? new Hl7ProcessingOptions();
        _options.Validate();
    }

    /// <summary>Processes messages without modifying them (e.g. to validate, convert or transfer).</summary>
    public Task<Hl7ProcessingResult> RunAsync(IHl7Source source, CancellationToken cancellationToken = default) =>
        RunAsync(source, (Func<Hl7Message, CancellationToken, ValueTask>?)null, cancellationToken);

    /// <summary>Processes messages, applying <paramref name="modify"/> to each. With parallelism, <paramref name="modify"/> must be thread-safe.</summary>
    public Task<Hl7ProcessingResult> RunAsync(IHl7Source source, Action<Hl7Message> modify, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(modify);
        // It may wait for something, such as a database, without giving its thread back.
        return RunAsync(source, (m, _) => new ValueTask(BlockingThreads.RunAsync(_options.MaxDegreeOfParallelism, () =>
        {
            modify(m);
            return Task.FromResult(true);
        })), cancellationToken);
    }

    /// <summary>Processes messages with an asynchronous modification (e.g. one that looks values up in a database).</summary>
    public async Task<Hl7ProcessingResult> RunAsync(IHl7Source source, Func<Hl7Message, CancellationToken, ValueTask>? modify,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var run = new Run(_options, modify);
        return await run.ExecuteAsync(source, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The state of one run; keeps <see cref="Hl7Pipeline"/> itself reusable and thread-safe.</summary>
    private sealed class Run(Hl7ProcessingOptions options, Func<Hl7Message, CancellationToken, ValueTask>? modify) : IDisposable
    {
        private readonly IHl7Validator? _validator = options.Validation.GetValidator();
        private readonly ConcurrentDictionary<long, Hl7MessageResult> _results = new();
        private readonly ConcurrentDictionary<string, byte> _fileNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<long, AwaitingFile> _awaitingFile = new();
        private readonly Stopwatch _clock = new();
        private readonly AuditWriter _audit = new(options.Audit, AuditWriter.NewRunId());
        private Hl7FileTransfer? _transfer;
        private List<ITransferDestination>? _destinations;
        private SemaphoreSlim? _transferGate;
        private OrderedAppender? _appender;
        private MessageSpool? _spool;
        private string? _stopReason;
        private string? _combinedFile; // once it is in place
        private long _processed;
        private long _succeeded;

        public async Task<Hl7ProcessingResult> ExecuteAsync(IHl7Source source, CancellationToken ct)
        {
            _audit.Write(new Hl7AuditEvent
            {
                Type = Hl7AuditEventType.RunStarted,
                SourceId = source.GetType().Name,
                Detail = $"parallelism={options.MaxDegreeOfParallelism}; output={options.Output.Mode}; validation={options.Validation.Level}; onFailure={options.Validation.OnFailure}",
            });
            try
            {
                var (singleFile, transfers) = await ExecuteCoreAsync(source, ct).ConfigureAwait(false);
                AuditRunCompleted(_stopReason is null ? "Completed" : "Stopped", singleFile,
                    _stopReason is null ? null : "Stopped early: see StopReason in the result.");
                var ordered = _results.OrderBy(r => r.Key).Select(r => r.Value).ToList();
                return new Hl7ProcessingResult(ordered, singleFile, transfers, _clock.Elapsed, _stopReason, _audit.RunId, _audit.Failures);
            }
            catch (Exception ex)
            {
                // The audit trail always shows how a run ended, even when it ends with an exception.
                AuditRunCompleted(IsCancellation(ex, ct) ? "Cancelled" : "Failed", _combinedFile, ex.GetType().Name);
                throw;
            }
        }

        private void AuditRunCompleted(string outcome, string? file, string? detail) => _audit.Write(new Hl7AuditEvent
        {
            Type = Hl7AuditEventType.RunCompleted,
            Outcome = outcome,
            File = file,
            Detail = detail,
            Counts = _results.Values.GroupBy(r => r.Status.ToString()).ToDictionary(g => g.Key, g => (long)g.Count()),
        });

        /// <summary>
        /// True only when the run itself was cancelled. Timeouts in your code (HttpClient, SQL...) also throw
        /// OperationCanceledException; those are ordinary failures of one message.
        /// </summary>
        private static bool IsCancellation(Exception ex, CancellationToken ct) => ex is OperationCanceledException && ct.IsCancellationRequested;

        private async Task<(string? SingleFile, IReadOnlyList<TransferResult> Transfers)> ExecuteCoreAsync(IHl7Source source, CancellationToken ct)
        {
            _clock.Start();
            using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            if (options.Transfer.Destinations.Count > 0)
            {
                _transfer = new Hl7FileTransfer(options.Transfer);
                _destinations = _transfer.CreateDestinations(options.Transfer.Destinations);
                _transferGate = new SemaphoreSlim(options.Transfer.MaxConcurrentTransfers);
            }

            BatchFileWriter? batch = null;
            try
            {
                if (options.Output.Mode == OutputMode.SingleFile)
                {
                    string path = Path.Combine(Path.GetFullPath(options.Output.Directory!), options.Output.ResolveSingleFileName(DateTime.Now));
                    batch = new BatchFileWriter(path, options.Output.File, options.Output.UseBatchEnvelope ? options.Output.BatchEnvelope : null);
                    await batch.StartAsync(ct).ConfigureAwait(false);
                    if (options.ResultHandlers.Count > 0 && !options.RetainMessages) _spool = new MessageSpool(path, options.Output.File.Permissions);
                    _appender = new OrderedAppender(batch, Math.Max(16, options.MaxDegreeOfParallelism * 4));
                }

                try
                {
                    await Parallel.ForEachAsync(
                        WithIndex(Hl7Source.ReadAsync(source, options.MaxDegreeOfParallelism, stopCts.Token), stopCts.Token),
                        new ParallelOptions { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism, CancellationToken = stopCts.Token },
                        async (entry, stopToken) =>
                        {
                            // Single-file mode: do not run too far ahead of the oldest unfinished message,
                            // so finished messages waiting for their turn cannot fill memory.
                            if (_appender is not null) await _appender.WaitForTurnAsync(entry.Index, stopToken).ConfigureAwait(false);
                            if (stopToken.IsCancellationRequested) return; // not started: leave it for the next run

                            // From here the message is seen through with the caller's token, not the stop token: when the
                            // run stops because of another message, this one must not be left written but unreported.
                            var (result, message) = await ProcessOneAsync(entry.Item, entry.Index, ct).ConfigureAwait(false);
                            await CompleteAsync(result, message, stopCts, ct).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stopReason is not null && !ct.IsCancellationRequested)
                {
                    // Stopped on purpose (FailureAction.Stop or ContinueOnError = false).
                }
                catch (Exception) when (batch is not null)
                {
                    // Cancelled, or the source failed: there will be no combined file, so say so for the messages meant for it.
                    await RecordAwaitingAsync(r => r with
                    {
                        Status = Hl7MessageStatus.Failed,
                        Stage = Hl7ProcessingStage.Output,
                        Error = "The combined file was not written because the run ended early.",
                    }).ConfigureAwait(false);
                    throw;
                }

                return batch is null ? (null, []) : await FinishSingleFileAsync(batch, ct).ConfigureAwait(false);
            }
            finally
            {
                if (batch is not null) await batch.DisposeAsync().ConfigureAwait(false);
                _destinations?.ForEach(d => d.Dispose());
            }
        }

        /// <summary>
        /// Puts the combined file in place and delivers it, and only then reports its messages: none of them has succeeded
        /// until the file exists.
        /// </summary>
        private async Task<(string? SingleFile, IReadOnlyList<TransferResult> Transfers)> FinishSingleFileAsync(BatchFileWriter batch, CancellationToken ct)
        {
            string? file = null;
            IReadOnlyList<TransferResult> transfers = [];
            Func<Hl7MessageResult, Hl7MessageResult> outcome = r => r with { OutputFile = file, Transfers = transfers };

            if (_stopReason is not null)
            {
                string error = $"The combined file was not written because the run stopped: {_stopReason}.";
                outcome = r => r with { Status = Hl7MessageStatus.Failed, Stage = Hl7ProcessingStage.Output, Error = error };
            }
            else
            {
                try
                {
                    // An empty file is not an HL7 file: whoever receives it would report a broken message.
                    bool isEmpty = batch.Count == 0 && !options.Output.UseBatchEnvelope;
                    _combinedFile = file = isEmpty ? null : await batch.CompleteAsync(ct).ConfigureAwait(false);
                    if (file is null)
                        outcome = r => r with { Status = Hl7MessageStatus.Skipped, Stage = Hl7ProcessingStage.Output, Error = "A file with the same name already exists." };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _stopReason = "the combined output file could not be written";
                    outcome = r => Failed(r, Hl7ProcessingStage.Output, ex, r.Message);
                }
                catch (OperationCanceledException)
                {
                    outcome = r => r with { Status = Hl7MessageStatus.Failed, Stage = Hl7ProcessingStage.Output, Error = "The combined file was not written because the run was cancelled." };
                }

                if (file is not null && _transfer is not null)
                {
                    (Hl7MessageStatus Status, string Error)? problem;
                    try
                    {
                        transfers = await _transfer.SendToAllAsync(file, string.Empty, _destinations!, ct, _audit).ConfigureAwait(false);
                        problem = NotDelivered(transfers);
                    }
                    catch (OperationCanceledException)
                    {
                        problem = (Hl7MessageStatus.Failed, "The run was cancelled during the transfer.");
                    }
                    if (problem is var (status, error))
                        outcome = r => r with { Status = status, Stage = Hl7ProcessingStage.Transfer, Error = error, OutputFile = file, Transfers = transfers };
                }
            }

            await RecordAwaitingAsync(outcome).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return (file, transfers);
        }

        private Task RecordAwaitingAsync(Func<Hl7MessageResult, Hl7MessageResult> outcome) =>
            Parallel.ForEachAsync(_awaitingFile,
                new ParallelOptions { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism, CancellationToken = CancellationToken.None },
                async (held, _) =>
                {
                    var (result, message, spooled, controlId, messageType) = held.Value;
                    result = outcome(result);
                    if (spooled is { } location)
                    {
                        try
                        {
                            message = await _spool!.ReadAsync(location).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Hl7Exception)
                        {
                            // Without the message the handlers could store the wrong thing (e.g. NULL), so they are not called.
                            result = result with { HandlerError = $"The handlers were not called: the message could not be read back ({ex.GetType().Name}).", HandlerException = ex };
                            Record(result, controlId, messageType);
                            return;
                        }
                    }
                    await RecordAsync(result, message, controlId, messageType).ConfigureAwait(false);
                });

        /// <summary>Why a file did not reach every destination, or null when it did.</summary>
        private static (Hl7MessageStatus Status, string Error)? NotDelivered(IReadOnlyList<TransferResult> transfers)
        {
            if (transfers.All(t => t.Succeeded)) return null;
            var status = transfers.Any(t => t.Status == TransferStatus.Failed) ? Hl7MessageStatus.Failed : Hl7MessageStatus.Skipped;
            return (status, string.Join("; ", transfers.Where(t => !t.Succeeded).Select(t => $"{t.Destination}: {t.Error}")));
        }

        /// <summary>A message in the combined file whose outcome is not known until that file is in place.</summary>
        private sealed record AwaitingFile(Hl7MessageResult Result, Hl7Message? Message, (long Offset, int Length)? Spooled,
            string? ControlId, string? MessageType);

        private async Task<(Hl7MessageResult Result, Hl7Message? Message)> ProcessOneAsync(Hl7SourceItem item, long index, CancellationToken ct)
        {
            var baseResult = new Hl7MessageResult
            {
                Index = index,
                SourceId = item.Id,
                SourcePath = item.SourcePath,
                Status = Hl7MessageStatus.Succeeded,
            };

            // 1. Parse
            Hl7Message message;
            if (item.ReadError is not null)
            {
                var unreadable = new ValidationResult([new ValidationIssue(ValidationSeverity.Error, "message", "READ", item.ReadError)]);
                return (await InvalidAsync(baseResult with { Stage = Hl7ProcessingStage.Parse, Error = item.ReadError }, item, null, unreadable, ct)
                    .ConfigureAwait(false), null);
            }
            if (item.Message is not null)
            {
                message = item.Message;
            }
            else if (!Hl7Message.TryParse(item.RawText, out message, out string? parseError))
            {
                var invalid = new ValidationResult([new ValidationIssue(ValidationSeverity.Error, "message", "PARSE", parseError!)]);
                return (await InvalidAsync(baseResult with { Stage = Hl7ProcessingStage.Parse, Error = parseError }, item, null, invalid, ct)
                    .ConfigureAwait(false), null);
            }

            // 2. Validate before modifying
            ValidationResult? validation = null;
            if (_validator is not null && options.Validation.When.HasFlag(ValidationStage.BeforeModify))
            {
                validation = SafeValidate(message);
                if (Fails(validation))
                    return (await InvalidAsync(baseResult with { Stage = Hl7ProcessingStage.ValidateBefore }, item, message, validation, ct)
                        .ConfigureAwait(false), message);
            }

            // 3. Modify
            string? original = item.RawText;
            if (modify is not null)
            {
                // The quarantine folder is for the message as it came, and this one is changed in place.
                if (original is null && _validator is not null && options.Validation is { OnFailure: FailureAction.Quarantine } v && v.When.HasFlag(ValidationStage.AfterModify))
                    original = message.ToString();
                try
                {
                    await modify(message, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!IsCancellation(ex, ct))
                {
                    return (Failed(baseResult, Hl7ProcessingStage.Modify, ex, message), message);
                }
            }

            // 4. Validate after modifying; without a modification, the result of step 2 still stands
            if (_validator is not null && options.Validation.When.HasFlag(ValidationStage.AfterModify) && (modify is not null || validation is null))
            {
                validation = SafeValidate(message);
                if (Fails(validation))
                    return (await InvalidAsync(baseResult with { Stage = Hl7ProcessingStage.ValidateAfter }, item with { RawText = original }, message, validation, ct)
                        .ConfigureAwait(false), message);
            }

            var result = baseResult with { Validation = validation, Message = options.RetainMessages ? message : null };

            // 5. Write and transfer (per-message mode; single-file output is appended in input order by CompleteAsync)
            if (options.Output.Mode == OutputMode.FilePerMessage)
            {
                string? written;
                try
                {
                    string baseName = options.Output.FileNaming.GetFileName(message, item, index);
                    var fileOptions = options.Output.File;
                    if (!_fileNames.TryAdd(baseName, 0))
                    {
                        // Another message in this run already uses this name (e.g. a repeated control ID): give this one a
                        // unique name, so it can never overwrite or be confused with the other. The random part matters:
                        // "A_2" could itself be the ID of a later message, which would then overwrite this one.
                        baseName = $"{baseName}_{index + 1}_{Guid.NewGuid().ToString("N")[..12]}";
                        fileOptions = fileOptions.WithOverwritePolicy(OverwritePolicy.Rename);
                    }
                    string path = Path.Combine(options.Output.Directory!, baseName + options.Output.FileExtension);
                    written = await OnBlockingThreadAsync(() => Hl7FileWriter.WriteAsync(message, path, fileOptions, ct)).ConfigureAwait(false);
                }
                catch (Exception ex) when (!IsCancellation(ex, ct))
                {
                    return (Failed(result, Hl7ProcessingStage.Output, ex, message), message);
                }

                if (written is null)
                    return (result with { Status = Hl7MessageStatus.Skipped, Stage = Hl7ProcessingStage.Output, Error = "A file with the same name already exists." }, message);

                result = result with { OutputFile = written };

                if (_transfer is not null)
                {
                    bool entered = false;
                    try
                    {
                        await _transferGate!.WaitAsync(ct).ConfigureAwait(false);
                        entered = true;
                        var transfers = await OnBlockingThreadAsync(() => _transfer.SendToAllAsync(written, string.Empty, _destinations!, ct, _audit)).ConfigureAwait(false);
                        result = result with { Transfers = transfers };
                        if (NotDelivered(transfers) is var (status, error))
                            return (result with { Status = status, Stage = Hl7ProcessingStage.Transfer, Error = error }, message);
                    }
                    catch (OperationCanceledException)
                    {
                        // The file is already written, so record it rather than leaving it unexplained.
                        return (result with { Status = Hl7MessageStatus.Failed, Stage = Hl7ProcessingStage.Transfer, Error = "The run was cancelled before the file was transferred." }, message);
                    }
                    finally
                    {
                        if (entered) _transferGate!.Release();
                    }
                }
            }
            return (result, message);
        }

        private Task<T> OnBlockingThreadAsync<T>(Func<Task<T>> work) => BlockingThreads.RunAsync(options.MaxDegreeOfParallelism, work);

        private async Task CompleteAsync(Hl7MessageResult result, Hl7Message? message, CancellationTokenSource stopCts, CancellationToken ct)
        {
            (long, int)? spooled = null;
            if (_appender is not null)
            {
                byte[]? bytes = null;
                try
                {
                    if (result.Succeeded)
                    {
                        byte[] encoded = Hl7Charset.Encode(message!.ToString(options.Output.File.SegmentTerminator), options.Output.File.TextEncoding);
                        if (_spool is not null) spooled = await _spool.WriteAsync(message, ct).ConfigureAwait(false);
                        bytes = encoded;
                    }
                }
                catch (Exception ex) when (ex is Hl7Exception or IOException or UnauthorizedAccessException)
                {
                    result = Failed(result, Hl7ProcessingStage.Output, ex, message);
                }
                try
                {
                    await _appender.SubmitAsync(result.Index, bytes, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result = Failed(result, Hl7ProcessingStage.Output, ex, message);
                    RequestStop(stopCts, "the combined output file could not be written");
                }
            }

            // In single-file mode a good message is only recorded once the whole file is in place (FinishSingleFileAsync).
            if (_appender is not null && result.Succeeded)
            {
                // The whole run waits here, so hold on to messages only if the caller asked to keep them anyway.
                var (controlId, messageType) = _audit.Enabled ? HeaderOf(message) : default;
                _awaitingFile[result.Index] = new(result, _spool is null && options.ResultHandlers.Count > 0 ? message : null, spooled, controlId, messageType);
            }
            else
                await RecordAsync(result, message).ConfigureAwait(false);

            long processed = Interlocked.Increment(ref _processed);
            long succeeded = result.Succeeded ? Interlocked.Increment(ref _succeeded) : Interlocked.Read(ref _succeeded);
            try
            {
                options.Progress?.Report(new Hl7Progress(processed, succeeded, processed - succeeded, _clock.Elapsed));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A display problem must not end the run.
            }

            bool invalid = result.Status is Hl7MessageStatus.Invalid or Hl7MessageStatus.Quarantined;
            if (invalid && options.Validation.OnFailure == FailureAction.Stop)
                RequestStop(stopCts, $"message '{Hl7SourceItem.OneLine(result.SourceId)}' failed validation");
            else if (!options.ContinueOnError && !result.Succeeded)
                RequestStop(stopCts, $"message '{Hl7SourceItem.OneLine(result.SourceId)}' did not succeed ({result.Status})");
        }

        /// <summary>Tells the result handlers and the audit trail about a message's final outcome.</summary>
        private async Task RecordAsync(Hl7MessageResult result, Hl7Message? message, string? controlId = null, string? messageType = null)
        {
            if (_audit.Enabled && message is not null) (controlId, messageType) = HeaderOf(message);
            // Until the changes are complete, the message still holds original data (names not yet anonymised, for example).
            var processed = result.Stage is Hl7ProcessingStage.Parse or Hl7ProcessingStage.ValidateBefore or Hl7ProcessingStage.Modify ? null : message;
            var failures = new List<Exception>();
            foreach (var handler in options.ResultHandlers)
            {
                try
                {
                    await handler.OnMessageCompletedAsync(result, processed, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Exception text can quote data (e.g. a SQL conversion error), so only its type is recorded here.
                    failures.Add(ex);
                    string error = $"{handler.GetType().Name} failed: {ex.GetType().Name}";
                    result = result with
                    {
                        HandlerError = failures.Count == 1 ? error : $"{result.HandlerError}; {error}",
                        HandlerException = failures.Count == 1 ? ex : new AggregateException(failures),
                    };
                }
            }

            Record(result, controlId, messageType);
        }

        private void Record(Hl7MessageResult result, string? controlId, string? messageType)
        {
            _results[result.Index] = result;
            if (_audit.Enabled) _audit.Write(AuditEventFor(result, controlId, messageType));
        }

        /// <summary>Real values are short. A hostile one of many megabytes must not fill the audit log.</summary>
        private static string? Short(string? value) => value is { Length: > 200 } ? value[..200] + "..." : value;

        private static (string? ControlId, string? MessageType) HeaderOf(Hl7Message? message)
        {
            try
            {
                return (Short(message?.ControlId), Short(message?.MessageType));
            }
            catch (Hl7Exception)
            {
                return default; // a malformed header: leave them out
            }
        }

        /// <summary>
        /// Built from codes, names and paths only: <see cref="Hl7MessageResult.Error"/> is not used, because parser and
        /// exception messages can quote message content.
        /// </summary>
        private static Hl7AuditEvent AuditEventFor(Hl7MessageResult result, string? controlId, string? messageType)
        {
            var codes = result.Validation?.Issues
                .Where(i => i.Severity == ValidationSeverity.Error)
                .Select(i => i.Code).Distinct().ToList();
            string? detail = (result.Exception, result.HandlerException) switch
            {
                (not null, _) => result.Exception.GetType().Name,
                (null, not null) => $"Result handler failed: {result.HandlerException.GetType().Name}",
                _ => null,
            };
            return new Hl7AuditEvent
            {
                Type = Hl7AuditEventType.MessageProcessed,
                Outcome = result.Status.ToString(),
                Stage = result.Stage.ToString(),
                SourceId = result.SourceId,
                SourcePath = result.SourcePath,
                ControlId = controlId,
                MessageType = messageType,
                File = result.OutputFile,
                IssueCodes = codes,
                Detail = detail,
            };
        }

        private void RequestStop(CancellationTokenSource stopCts, string reason)
        {
            Interlocked.CompareExchange(ref _stopReason, reason, null);
            stopCts.Cancel();
        }

        private bool Fails(ValidationResult v) => v.HasErrors || (options.Validation.TreatWarningsAsErrors && v.HasWarnings);

        private async Task<Hl7MessageResult> InvalidAsync(Hl7MessageResult result, Hl7SourceItem item, Hl7Message? message,
            ValidationResult validation, CancellationToken ct)
        {
            result = result with
            {
                Status = Hl7MessageStatus.Invalid,
                Validation = validation,
                Message = options.RetainMessages ? message : null,
                Error = result.Error ?? $"Validation failed with {validation.Issues.Count(i => i.Severity == ValidationSeverity.Error || options.Validation.TreatWarningsAsErrors)} problem(s).",
            };
            if (options.Validation.OnFailure != FailureAction.Quarantine) return result;

            try
            {
                string dir = Path.GetFullPath(options.Validation.QuarantineDirectory!);
                string name = FileNamingStrategy.BySourceName.GetFileName(message ?? PlaceholderMessage, item, result.Index);
                string? original = item.RawText ?? message?.ToString();
                var permissions = options.Output.File.Permissions;
                string? written = null;
                if (original is not null)
                {
                    byte[] content = EncodeForQuarantine(original);
                    written = await OnBlockingThreadAsync(() => SafeFile.WriteAsync(Path.Combine(dir, name + ".hl7"), OverwritePolicy.Rename, content, ct, permissions)).ConfigureAwait(false);
                }

                // The report lists locations and rule codes only, never field values.
                string report = $"Source: {Hl7SourceItem.OneLine(item.Id)}{Environment.NewLine}Stage: {result.Stage}{Environment.NewLine}{validation}{Environment.NewLine}";
                byte[] reportBytes = Encoding.UTF8.GetBytes(report);
                string reportPath = written is null ? Path.Combine(dir, name + SafeFile.ReportExtension) : Path.ChangeExtension(written, SafeFile.ReportExtension);
                string? reportWritten = await OnBlockingThreadAsync(() => SafeFile.WriteAsync(reportPath, OverwritePolicy.Rename, reportBytes, ct, permissions)).ConfigureAwait(false);

                return result with { Status = Hl7MessageStatus.Quarantined, OutputFile = written ?? reportWritten };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return result with { Error = $"{result.Error} The message could not be quarantined: {ex.Message}" };
            }
        }

        /// <summary>
        /// A quarantined message may have a wrong character set declaration; keep its text whatever happens. A byte-order mark then
        /// says that it is UTF-8 and not what it declares, so that it is not misread when it is processed again.
        /// </summary>
        private byte[] EncodeForQuarantine(string text)
        {
            try
            {
                return Hl7Charset.Encode(text, options.Output.File.TextEncoding);
            }
            catch (Hl7Exception)
            {
                return [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text)];
            }
        }

        private static readonly Hl7Message PlaceholderMessage = Hl7Message.Create("ACK", "0");

        private Hl7MessageResult Failed(Hl7MessageResult result, Hl7ProcessingStage stage, Exception ex, Hl7Message? message) =>
            result with
            {
                Status = Hl7MessageStatus.Failed,
                Stage = stage,
                // Exceptions from your modification code can quote patient data, so only their type goes in Error
                // (which can end up in logs or the database); the exception itself is kept in Exception.
                // The same goes for custom file naming; file system errors and this library's own messages are safe to show.
                Error = stage != Hl7ProcessingStage.Modify && ex is (IOException or UnauthorizedAccessException or Hl7Exception)
                    ? $"{ex.GetType().Name}: {ex.Message}"
                    : $"{ex.GetType().Name} thrown {(stage == Hl7ProcessingStage.Modify ? "by the modification" : "while writing the message")}. See Exception for details.",
                Exception = ex,
                Message = options.RetainMessages ? message : null,
            };

        /// <summary>
        /// A validator that throws (a bug in a custom rule, a regular expression timeout...) fails only this message.
        /// </summary>
        private ValidationResult SafeValidate(Hl7Message message)
        {
            try
            {
                return _validator!.Validate(message)
                    ?? new ValidationResult([new ValidationIssue(ValidationSeverity.Error, "message", "VALIDATOR_ERROR", "The validator returned no result.")]);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new ValidationResult([new ValidationIssue(ValidationSeverity.Error, "message", "VALIDATOR_ERROR",
                    $"The validator failed with {ex.GetType().Name}.")]);
            }
        }

        public void Dispose()
        {
            _transferGate?.Dispose();
            _appender?.Dispose();
            _spool?.Dispose();
        }

        private static async IAsyncEnumerable<(Hl7SourceItem Item, long Index)> WithIndex(IAsyncEnumerable<Hl7SourceItem> items,
            [EnumeratorCancellation] CancellationToken ct)
        {
            long i = 0;
            await foreach (var item in items.WithCancellation(ct).ConfigureAwait(false))
                yield return (item, i++);
        }
    }

    /// <summary>
    /// Keeps processed messages on disk, not in memory, until the combined file is in place and the result handlers can be
    /// called. The file is private like the output, is deleted at the end of the run, and has a temporary file's name, so
    /// the retention clean-up removes it after a crash.
    /// </summary>
    private sealed class MessageSpool : IDisposable
    {
        private readonly string _path;
        private readonly FileStream _file;
        private long _length;

        public MessageSpool(string finalPath, FilePermissions permissions)
        {
            _path = SafeFile.TempPathFor(finalPath);
            _file = SafeFile.CreateNew(_path, permissions, access: FileAccess.ReadWrite);
        }

        public async Task<(long Offset, int Length)> WriteAsync(Hl7Message message, CancellationToken ct)
        {
            byte[] bytes = Encoding.Unicode.GetBytes(message.ToString());
            long offset = Interlocked.Add(ref _length, bytes.Length) - bytes.Length; // each worker writes its own part of the file
            // A small piece goes to the system's own cache at once, sooner than another thread could take it over.
            if (bytes.Length <= SafeRead.SmallFile) RandomAccess.Write(_file.SafeFileHandle, bytes, offset);
            else await RandomAccess.WriteAsync(_file.SafeFileHandle, bytes, offset, ct).ConfigureAwait(false);
            return (offset, bytes.Length);
        }

        public async Task<Hl7Message> ReadAsync((long Offset, int Length) location)
        {
            byte[] bytes = new byte[location.Length];
            for (int done = 0, read; done < bytes.Length; done += read)
            {
                read = bytes.Length <= SafeRead.SmallFile
                    ? RandomAccess.Read(_file.SafeFileHandle, bytes.AsSpan(done), location.Offset + done)
                    : await RandomAccess.ReadAsync(_file.SafeFileHandle, bytes.AsMemory(done), location.Offset + done).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
            }
            return Hl7Message.Parse(Encoding.Unicode.GetString(bytes));
        }

        public void Dispose()
        {
            _file.Dispose();
            SafeFile.TryDelete(_path);
        }
    }

    /// <summary>
    /// Writes messages to the combined file in input order even though workers finish in any order:
    /// results that arrive early wait in memory until the ones before them have been written. At most
    /// <paramref name="window"/> messages may be in progress or waiting, which caps the memory used.
    /// </summary>
    private sealed class OrderedAppender(BatchFileWriter writer, int window) : IDisposable
    {
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly Dictionary<long, byte[]?> _pending = [];
        private readonly Lock _advanceLock = new();
        private TaskCompletionSource _advanced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _next;

        /// <summary>
        /// Waits until <paramref name="index"/> is within the window of the oldest unwritten message. Never blocks
        /// that oldest message itself, so the run always makes progress.
        /// </summary>
        public async Task WaitForTurnAsync(long index, CancellationToken ct)
        {
            while (true)
            {
                Task advanced;
                lock (_advanceLock)
                {
                    if (index < Interlocked.Read(ref _next) + window) return;
                    advanced = _advanced.Task;
                }
                await advanced.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        private void SignalAdvance()
        {
            TaskCompletionSource previous;
            lock (_advanceLock)
            {
                previous = _advanced;
                _advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            previous.TrySetResult();
        }

        public async Task SubmitAsync(long index, byte[]? message, CancellationToken ct)
        {
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _pending[index] = message;
                bool advanced = false;
                while (_pending.Remove(_next, out byte[]? ready))
                {
                    if (ready is not null) await writer.AppendAsync(ready, ct).ConfigureAwait(false);
                    Interlocked.Increment(ref _next);
                    advanced = true;
                }
                if (advanced) SignalAdvance();
            }
            finally
            {
                _lock.Release();
            }
        }

        public void Dispose() => _lock.Dispose();
    }
}
