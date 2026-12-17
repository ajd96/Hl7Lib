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
        return RunAsync(source, (m, _) => { modify(m); return ValueTask.CompletedTask; }, cancellationToken);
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
        private readonly Stopwatch _clock = new();
        private readonly AuditWriter _audit = new(options.Audit, AuditWriter.NewRunId());
        private Hl7FileTransfer? _transfer;
        private List<ITransferDestination>? _destinations;
        private SemaphoreSlim? _transferGate;
        private OrderedAppender? _appender;
        private string? _stopReason;
        private long _processed;
        private long _succeeded;

        public async Task<Hl7ProcessingResult> ExecuteAsync(IHl7Source source, CancellationToken ct)
        {
            _clock.Start();
            using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            string? singleFile = null;
            IReadOnlyList<TransferResult> singleFileTransfers = [];
            _audit.Write(new Hl7AuditEvent
            {
                Type = Hl7AuditEventType.RunStarted,
                SourceId = source.GetType().Name,
                Detail = $"parallelism={options.MaxDegreeOfParallelism}; output={options.Output.Mode}; validation={options.Validation.Level}; onFailure={options.Validation.OnFailure}",
            });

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
                    _appender = new OrderedAppender(batch, Math.Max(16, options.MaxDegreeOfParallelism * 4));
                }

                try
                {
                    await Parallel.ForEachAsync(
                        WithIndex(source.ReadAsync(stopCts.Token), stopCts.Token),
                        new ParallelOptions { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism, CancellationToken = stopCts.Token },
                        async (entry, token) =>
                        {
                            // Single-file mode: do not run too far ahead of the oldest unfinished message,
                            // so finished messages waiting for their turn cannot fill memory.
                            if (_appender is not null) await _appender.WaitForTurnAsync(entry.Index, token).ConfigureAwait(false);
                            var (result, message) = await ProcessOneAsync(entry.Item, entry.Index, token).ConfigureAwait(false);
                            await CompleteAsync(entry.Item, result, message, stopCts, token).ConfigureAwait(false);
                        }).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stopReason is not null && !ct.IsCancellationRequested)
                {
                    // Stopped on purpose (FailureAction.Stop or ContinueOnError = false).
                }

                if (batch is not null && _stopReason is null)
                {
                    singleFile = await batch.CompleteAsync(ct).ConfigureAwait(false);
                    if (singleFile is not null && _transfer is not null)
                        singleFileTransfers = await _transfer.SendToAllAsync(singleFile, string.Empty, _destinations!, ct, _audit).ConfigureAwait(false);
                }
            }
            finally
            {
                if (batch is not null) await batch.DisposeAsync().ConfigureAwait(false);
                _destinations?.ForEach(d => d.Dispose());
            }

            var ordered = _results.OrderBy(r => r.Key).Select(r => r.Value).ToList();
            _audit.Write(new Hl7AuditEvent
            {
                Type = Hl7AuditEventType.RunCompleted,
                Outcome = _stopReason is null ? (ct.IsCancellationRequested ? "Cancelled" : "Completed") : "Stopped",
                File = singleFile,
                Detail = _stopReason is null ? null : "Stopped early: see StopReason in the result.",
                Counts = ordered.GroupBy(r => r.Status.ToString()).ToDictionary(g => g.Key, g => (long)g.Count()),
            });
            return new Hl7ProcessingResult(ordered, singleFile, singleFileTransfers, _clock.Elapsed, _stopReason, _audit.RunId, _audit.Failures);
        }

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
            if (modify is not null)
            {
                try
                {
                    await modify(message, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return (Failed(baseResult, Hl7ProcessingStage.Modify, ex, message), message);
                }
            }

            // 4. Validate after modifying
            if (_validator is not null && options.Validation.When.HasFlag(ValidationStage.AfterModify))
            {
                validation = SafeValidate(message);
                if (Fails(validation))
                    return (await InvalidAsync(baseResult with { Stage = Hl7ProcessingStage.ValidateAfter }, item, message, validation, ct)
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
                        // unique name, so it can never overwrite or be confused with the other.
                        baseName = $"{baseName}_{index + 1}";
                        fileOptions = fileOptions.WithOverwritePolicy(OverwritePolicy.Rename);
                    }
                    string path = Path.Combine(options.Output.Directory!, baseName + options.Output.FileExtension);
                    written = await Hl7FileWriter.WriteAsync(message, path, fileOptions, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return (Failed(result, Hl7ProcessingStage.Output, ex, message), message);
                }

                if (written is null)
                    return (result with { Status = Hl7MessageStatus.Skipped, Stage = Hl7ProcessingStage.Output, Error = "A file with the same name already exists." }, message);

                result = result with { OutputFile = written };

                if (_transfer is not null)
                {
                    await _transferGate!.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var transfers = await _transfer.SendToAllAsync(written, string.Empty, _destinations!, ct, _audit).ConfigureAwait(false);
                        result = result with { Transfers = transfers };
                        if (transfers.Any(t => t.Status == TransferStatus.Failed))
                        {
                            string errors = string.Join("; ", transfers.Where(t => t.Status == TransferStatus.Failed).Select(t => $"{t.Destination}: {t.Error}"));
                            return (result with { Status = Hl7MessageStatus.Failed, Stage = Hl7ProcessingStage.Transfer, Error = errors }, message);
                        }
                    }
                    finally
                    {
                        _transferGate.Release();
                    }
                }
            }
            return (result, message);
        }

        private async Task CompleteAsync(Hl7SourceItem item, Hl7MessageResult result, Hl7Message? message,
            CancellationTokenSource stopCts, CancellationToken ct)
        {
            if (_appender is not null)
            {
                string? text = result.Status == Hl7MessageStatus.Succeeded ? message!.ToString(options.Output.File.SegmentTerminator) : null;
                try
                {
                    await _appender.SubmitAsync(result.Index, text, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result = Failed(result, Hl7ProcessingStage.Output, ex, message);
                    RequestStop(stopCts, "the combined output file could not be written");
                }
            }

            foreach (var handler in options.ResultHandlers)
            {
                try
                {
                    await handler.OnMessageCompletedAsync(result, message, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Exception text can quote data (e.g. a SQL conversion error), so only its type is recorded here.
                    result = result with { HandlerError = $"{handler.GetType().Name} failed: {ex.GetType().Name}", HandlerException = ex };
                }
            }

            _results[result.Index] = result;
            if (_audit.Enabled) _audit.Write(AuditEventFor(result, message));
            long processed = Interlocked.Increment(ref _processed);
            long succeeded = result.Succeeded ? Interlocked.Increment(ref _succeeded) : Interlocked.Read(ref _succeeded);
            options.Progress?.Report(new Hl7Progress(processed, succeeded, processed - succeeded, _clock.Elapsed));

            bool invalid = result.Status is Hl7MessageStatus.Invalid or Hl7MessageStatus.Quarantined;
            if (invalid && options.Validation.OnFailure == FailureAction.Stop)
                RequestStop(stopCts, $"message '{result.SourceId}' failed validation");
            else if (!options.ContinueOnError && !result.Succeeded)
                RequestStop(stopCts, $"message '{result.SourceId}' did not succeed ({result.Status})");
        }

        /// <summary>
        /// Built from codes, names and paths only: <see cref="Hl7MessageResult.Error"/> is not used, because parser and
        /// exception messages can quote message content.
        /// </summary>
        private static Hl7AuditEvent AuditEventFor(Hl7MessageResult result, Hl7Message? message)
        {
            string? controlId = null, messageType = null;
            if (message is not null)
            {
                try
                {
                    controlId = message.ControlId;
                    messageType = message.MessageType;
                }
                catch (Hl7Exception)
                {
                    // A malformed header: leave them out.
                }
            }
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
                    byte[] content = options.Output.File.TextEncoding.GetBytes(original);
                    written = await SafeFile.WriteAsync(Path.Combine(dir, name + ".hl7"), OverwritePolicy.Rename,
                        (s, token) => s.WriteAsync(content, token).AsTask(), ct, permissions).ConfigureAwait(false);
                }

                // The report lists locations and rule codes only, never field values.
                string report = $"Source: {item.Id}{Environment.NewLine}Stage: {result.Stage}{Environment.NewLine}{validation}{Environment.NewLine}";
                byte[] reportBytes = Encoding.UTF8.GetBytes(report);
                string reportPath = written is null ? Path.Combine(dir, name + ".errors.txt") : Path.ChangeExtension(written, ".errors.txt");
                string? reportWritten = await SafeFile.WriteAsync(reportPath, OverwritePolicy.Rename,
                    (s, token) => s.WriteAsync(reportBytes, token).AsTask(), ct, permissions).ConfigureAwait(false);

                return result with { Status = Hl7MessageStatus.Quarantined, OutputFile = written ?? reportWritten };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return result with { Error = $"{result.Error} The message could not be quarantined: {ex.Message}" };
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
                Error = stage == Hl7ProcessingStage.Modify
                    ? $"{ex.GetType().Name} thrown by the modification. See Exception for details."
                    : $"{ex.GetType().Name}: {ex.Message}",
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
                return _validator!.Validate(message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new ValidationResult([new ValidationIssue(ValidationSeverity.Error, "message", "VALIDATOR_ERROR",
                    $"The validator failed with {ex.GetType().Name}.")]);
            }
        }

        public void Dispose()
        {
            _transferGate?.Dispose();
            _appender?.Dispose();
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
    /// Writes messages to the combined file in input order even though workers finish in any order:
    /// results that arrive early wait in memory until the ones before them have been written. At most
    /// <paramref name="window"/> messages may be in progress or waiting, which caps the memory used.
    /// </summary>
    private sealed class OrderedAppender(BatchFileWriter writer, int window) : IDisposable
    {
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly Dictionary<long, string?> _pending = [];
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

        public async Task SubmitAsync(long index, string? text, CancellationToken ct)
        {
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _pending[index] = text;
                bool advanced = false;
                while (_pending.Remove(_next, out string? ready))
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
