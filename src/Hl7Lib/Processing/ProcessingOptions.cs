using Hl7Lib.Output;
using Hl7Lib.Sources;
using Hl7Lib.Transfer;
using Hl7Lib.Validation;

namespace Hl7Lib.Processing;

public enum ValidationLevel
{
    None,

    /// <summary>Basic structure and required MSH fields (<see cref="StructuralValidator"/>).</summary>
    Structural,

    /// <summary>Structural checks plus your <see cref="ValidationOptions.RuleSet"/>.</summary>
    Rules,
}

[Flags]
public enum ValidationStage
{
    BeforeModify = 1,
    AfterModify = 2,
    Both = BeforeModify | AfterModify,
}

public enum FailureAction
{
    /// <summary>Report the message as invalid and carry on with the others.</summary>
    Skip,

    /// <summary>Copy the original message and a list of its problems to the quarantine folder, then carry on.</summary>
    Quarantine,

    /// <summary>Stop the whole run.</summary>
    Stop,
}

public sealed class ValidationOptions
{
    private ValidationLevel? _level;

    /// <summary>
    /// Default: <see cref="ValidationLevel.Rules"/> when <see cref="RuleSet"/> is set, otherwise
    /// <see cref="ValidationLevel.Structural"/>. Choosing Structural and also setting a rule set is refused, because the
    /// rules would silently not run; None turns all validation off.
    /// </summary>
    public ValidationLevel Level
    {
        get => _level ?? (RuleSet is null ? ValidationLevel.Structural : ValidationLevel.Rules);
        set => _level = value;
    }

    /// <summary>Your rules. Setting them is enough to use them (see <see cref="Level"/>).</summary>
    public Hl7RuleSet? RuleSet { get; set; }

    /// <summary>
    /// A custom validator (e.g. an adapter to a full-conformance library). It replaces the built-in structural checks. When
    /// <see cref="RuleSet"/> is set too, both run.
    /// </summary>
    public IHl7Validator? Validator { get; set; }

    /// <summary>Default: <see cref="ValidationStage.Both"/>. In a run without a modification, each message is checked once.</summary>
    public ValidationStage When { get; set; } = ValidationStage.Both;

    /// <summary>What happens to a message that fails validation or cannot be parsed. Default: <see cref="FailureAction.Skip"/>.</summary>
    public FailureAction OnFailure { get; set; } = FailureAction.Skip;

    /// <summary>Required with <see cref="FailureAction.Quarantine"/>.</summary>
    public string? QuarantineDirectory { get; set; }

    public bool TreatWarningsAsErrors { get; set; }

    internal IHl7Validator? GetValidator() => Level switch
    {
        ValidationLevel.None => null,
        ValidationLevel.Structural when RuleSet is not null => throw new InvalidOperationException(
            "Validation.RuleSet is set but Level is Structural, so the rules would not run. Remove the Level setting or use ValidationLevel.Rules."),
        ValidationLevel.Structural => Validator ?? StructuralValidator.Instance,
        _ when RuleSet is null => Validator ?? throw new InvalidOperationException("ValidationLevel.Rules needs a RuleSet (or a custom Validator)."),
        _ when Validator is null || ReferenceEquals((Validator as MessageTypeRules)?.RuleSet ?? Validator, RuleSet) => RuleSet,
        _ => new BothValidators(Validator, RuleSet),
    };

    private sealed class BothValidators(IHl7Validator first, IHl7Validator second) : IHl7Validator
    {
        public ValidationResult Validate(Hl7Message message) => ValidationResult.Combine(first.Validate(message), second.Validate(message));
    }
}

/// <summary>Settings for <see cref="Hl7Pipeline"/>.</summary>
public sealed class Hl7ProcessingOptions
{
    /// <summary>
    /// How many messages are processed at the same time. Default 1 (one at a time). Use
    /// <c>Environment.ProcessorCount</c> to use every core, or a higher number when the per-message work
    /// waits on a database, API or network share.
    /// </summary>
    public int MaxDegreeOfParallelism { get; set; } = 1;

    public ValidationOptions Validation { get; set; } = new();

    public OutputOptions Output { get; set; } = new();

    /// <summary>Delivery of output files. Nothing is transferred unless <see cref="TransferOptions.Destinations"/> has entries.</summary>
    public TransferOptions Transfer { get; set; } = new();

    /// <summary>
    /// Default true: a failed message is reported and the run carries on. When false, the run stops at the first
    /// message that does not succeed.
    /// </summary>
    public bool ContinueOnError { get; set; } = true;

    /// <summary>
    /// Keep each processed <see cref="Hl7Message"/> in the results (needed to get messages back in memory).
    /// Default true; set false for very large runs that only write files.
    /// </summary>
    public bool RetainMessages { get; set; } = true;

    /// <summary>Receives a progress update after each message. Called from worker threads. Exceptions from it are ignored.</summary>
    public IProgress<Hl7Progress>? Progress { get; set; }

    /// <summary>Called after each message, e.g. to update a database row. Must be thread-safe.</summary>
    public List<IHl7ResultHandler> ResultHandlers { get; } = [];

    /// <summary>
    /// Receives an audit trail of the run: start, one event per message (status, stage, file, validation rule codes)
    /// and per file transfer, and a summary at the end. No field values are recorded. A failing sink never stops the
    /// run; failures are counted in <see cref="Hl7ProcessingResult.AuditFailures"/>. Default null: no audit.
    /// </summary>
    public Hl7Lib.Audit.IHl7AuditSink? Audit { get; set; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxDegreeOfParallelism, 1);
        // Checked here so that the run does not end halfway, with files written that are not reported.
        foreach (var (value, name) in new (object?, string)[]
        {
            (Validation, nameof(Validation)), (Transfer, nameof(Transfer)), (Output, nameof(Output)), (Output?.File, "Output.File"),
            (Output?.FileNaming, "Output.FileNaming"), (Output?.FileExtension, "Output.FileExtension"),
            (Output?.SingleFileName, "Output.SingleFileName"), (Output?.BatchEnvelope, "Output.BatchEnvelope"),
        })
        {
            if (value is null) throw new InvalidOperationException($"{name} cannot be null.");
        }
        if (ResultHandlers.Contains(null!)) throw new InvalidOperationException("ResultHandlers cannot contain null.");
        if (FileNamingStrategy.Sanitize("x" + Output!.FileExtension) != "x" + Output.FileExtension)
            throw new InvalidOperationException("Output.FileExtension has characters that a file name cannot have.");
        if (Output.Mode != OutputMode.None && string.IsNullOrWhiteSpace(Output.Directory))
            throw new InvalidOperationException("Output.Directory is required when Output.Mode writes files.");
        if (Validation.OnFailure == FailureAction.Quarantine && string.IsNullOrWhiteSpace(Validation.QuarantineDirectory))
            throw new InvalidOperationException("Validation.QuarantineDirectory is required with FailureAction.Quarantine.");
        if (Transfer.Destinations.Count > 0 && Output.Mode == OutputMode.None)
            throw new InvalidOperationException("Transfer destinations need output files: set Output.Mode to FilePerMessage or SingleFile.");
        _ = Validation.GetValidator();
        Transfer.Validate();
    }
}

public sealed record Hl7Progress(long Processed, long Succeeded, long NotSucceeded, TimeSpan Elapsed);

/// <summary>
/// Runs once for each message when its outcome is final (e.g. SQL write-back). In
/// <see cref="OutputMode.SingleFile"/> mode that is after the combined file has been written and transferred, so a message
/// is never reported as succeeded before it is safely on disk.
/// </summary>
public interface IHl7ResultHandler
{
    /// <param name="result">The outcome.</param>
    /// <param name="message">
    /// The processed message, or null if it could not be parsed or your changes to it were not completed (it failed the first
    /// validation, or your code threw): what is stored as the processed message must not be the original.
    /// </param>
    /// <param name="cancellationToken">
    /// Not cancelled with the run: the message has already been dealt with, and the record of it should not be lost. Use a
    /// timeout of your own.
    /// </param>
    ValueTask OnMessageCompletedAsync(Hl7MessageResult result, Hl7Message? message, CancellationToken cancellationToken);
}

public enum Hl7MessageStatus
{
    Succeeded,

    /// <summary>
    /// Not written, or not delivered to at least one destination, because a file with the same name exists there and the
    /// policy is Skip.
    /// </summary>
    Skipped,

    /// <summary>Failed validation (or could not be parsed) and was skipped.</summary>
    Invalid,

    /// <summary>Failed validation (or could not be parsed) and was copied to the quarantine folder.</summary>
    Quarantined,

    /// <summary>An error while modifying, writing or transferring the message.</summary>
    Failed,
}

public enum Hl7ProcessingStage
{
    Parse,
    ValidateBefore,
    Modify,
    ValidateAfter,
    Output,
    Transfer,
    Completed,
}

/// <summary>The outcome for one message.</summary>
public sealed record Hl7MessageResult
{
    public required long Index { get; init; }
    public required string SourceId { get; init; }
    public string? SourcePath { get; init; }
    public required Hl7MessageStatus Status { get; init; }

    /// <summary>Where processing finished: <see cref="Hl7ProcessingStage.Completed"/>, or the stage that failed.</summary>
    public Hl7ProcessingStage Stage { get; init; } = Hl7ProcessingStage.Completed;

    /// <summary>
    /// The message (when <see cref="Hl7ProcessingOptions.RetainMessages"/> is true). When processing ended at
    /// <see cref="Hl7ProcessingStage.ValidateBefore"/> or <see cref="Hl7ProcessingStage.Modify"/>, your changes were not made,
    /// or only partly: it then still holds original data.
    /// </summary>
    public Hl7Message? Message { get; init; }

    /// <summary>The file written for this message (per-message mode), or the quarantine file.</summary>
    public string? OutputFile { get; init; }

    public ValidationResult? Validation { get; init; }

    /// <summary>
    /// What went wrong. Contains no field values from the library itself; for exceptions thrown by your
    /// modification code only the exception type is included (the exception is in <see cref="Exception"/>).
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// The exception behind a Failed result, for logging in your own code. Its message may quote patient data
    /// if your code put it there, so treat it as sensitive.
    /// </summary>
    public Exception? Exception { get; init; }

    public IReadOnlyList<TransferResult> Transfers { get; init; } = [];

    /// <summary>Set when a result handler (e.g. SQL write-back) failed for this message; names each one that did.</summary>
    public string? HandlerError { get; init; }

    /// <summary>The exception behind <see cref="HandlerError"/>, or an <see cref="AggregateException"/> if several handlers failed. Treat its message as sensitive.</summary>
    public Exception? HandlerException { get; init; }

    public bool Succeeded => Status == Hl7MessageStatus.Succeeded;

    /// <summary>For logs: leaves out the message and the exceptions, which can hold patient data.</summary>
    public override string ToString() =>
        Hl7SourceItem.OneLine($"Hl7MessageResult {{ Index = {Index}, SourceId = {SourceId}, Status = {Status}, Stage = {Stage}, OutputFile = {OutputFile}, Error = {Error}, HandlerError = {HandlerError} }}")!;
}

/// <summary>The outcome of a pipeline run.</summary>
public sealed class Hl7ProcessingResult
{
    internal Hl7ProcessingResult(IReadOnlyList<Hl7MessageResult> messages, string? singleFile,
        IReadOnlyList<TransferResult> singleFileTransfers, TimeSpan elapsed, string? stopReason,
        string runId = "", long auditFailures = 0)
    {
        RunId = runId;
        AuditFailures = auditFailures;
        Messages = messages;
        SingleFile = singleFile;
        SingleFileTransfers = singleFileTransfers;
        Elapsed = elapsed;
        StopReason = stopReason;
    }

    /// <summary>Identifies this run in the audit trail.</summary>
    public string RunId { get; }

    /// <summary>How many audit events could not be written (always 0 without <see cref="Hl7ProcessingOptions.Audit"/>).</summary>
    public long AuditFailures { get; }

    /// <summary>One result per message, in input order.</summary>
    public IReadOnlyList<Hl7MessageResult> Messages { get; }

    /// <summary>
    /// The combined file in <see cref="OutputMode.SingleFile"/> mode. Null if it could not be written, was skipped, or would have
    /// been empty: without a batch envelope, a run with no message for it writes no file.
    /// </summary>
    public string? SingleFile { get; }

    public IReadOnlyList<TransferResult> SingleFileTransfers { get; }

    public TimeSpan Elapsed { get; }

    /// <summary>Why the run stopped early, or null if it processed everything.</summary>
    public string? StopReason { get; }

    public bool WasStopped => StopReason is not null;

    public int Total => Messages.Count;
    public int SucceededCount => Messages.Count(m => m.Status == Hl7MessageStatus.Succeeded);
    public int SkippedCount => Messages.Count(m => m.Status == Hl7MessageStatus.Skipped);
    public int InvalidCount => Messages.Count(m => m.Status == Hl7MessageStatus.Invalid);
    public int QuarantinedCount => Messages.Count(m => m.Status == Hl7MessageStatus.Quarantined);
    public int FailedCount => Messages.Count(m => m.Status == Hl7MessageStatus.Failed);
    public int HandlerErrorCount => Messages.Count(m => m.HandlerError is not null);

    public IEnumerable<string> OutputFiles =>
        SingleFile is not null ? [SingleFile] : Messages.Where(m => m.Status == Hl7MessageStatus.Succeeded && m.OutputFile is not null).Select(m => m.OutputFile!);

    public IEnumerable<Hl7Message> SucceededMessages =>
        Messages.Where(m => m.Succeeded && m.Message is not null).Select(m => m.Message!);

    public override string ToString() =>
        $"{Total} messages in {Elapsed.TotalSeconds:F2}s: {SucceededCount} succeeded, {InvalidCount} invalid, " +
        $"{QuarantinedCount} quarantined, {FailedCount} failed, {SkippedCount} skipped" +
        (WasStopped ? $" (stopped: {StopReason})" : string.Empty);
}
