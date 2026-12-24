using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Hl7Lib.Audit;
using Hl7Lib.Output;
using Hl7Lib.Processing;

namespace Hl7Lib.Transfer;

/// <summary>Somewhere a finished file can be delivered. Implement this to add SFTP, cloud storage, etc.</summary>
public interface ITransferDestination : IDisposable
{
    /// <summary>A description for results and logs, e.g. the folder path.</summary>
    string Name { get; }

    /// <summary>Delivers one file. <paramref name="relativeFolder"/> is a sub-folder to recreate at the destination, or empty.</summary>
    Task<TransferResult> SendAsync(string sourceFile, string relativeFolder, CancellationToken cancellationToken);
}

/// <summary>
/// Copies or moves completed <c>.hl7</c> files to one or more local or network folders, on Windows and Linux.
/// Each copy is written under a temporary name and renamed when complete, so a system watching the destination
/// never picks up a half-written file.
/// </summary>
public sealed class Hl7FileTransfer
{
    private readonly TransferOptions _options;

    public Hl7FileTransfer(TransferOptions? options = null)
    {
        _options = options ?? new TransferOptions();
        _options.Validate();
    }

    public TransferOptions Options => _options;

    /// <summary>Sends one file to a destination folder.</summary>
    public async Task<TransferResult> TransferFileAsync(string sourceFile, TransferDestination destination,
        CancellationToken cancellationToken = default)
    {
        var report = await TransferFilesAsync([sourceFile], [destination], cancellationToken).ConfigureAwait(false);
        return report.Results[0];
    }

    /// <summary>Sends several files to one or more destination folders.</summary>
    public Task<TransferReport> TransferFilesAsync(IEnumerable<string> sourceFiles, IEnumerable<TransferDestination> destinations,
        CancellationToken cancellationToken = default) =>
        TransferCoreAsync(sourceFiles.Select(f => (Path.GetFullPath(f), string.Empty, (string?)null)), CreateDestinations(destinations), cancellationToken);

    /// <summary>
    /// Sends every matching file in a folder to one or more destinations. With <paramref name="recursive"/>,
    /// the sub-folder structure is recreated at each destination. A destination inside the source folder is left out of what is sent.
    /// </summary>
    public Task<TransferReport> TransferFolderAsync(string sourceDirectory, IEnumerable<TransferDestination> destinations,
        string searchPattern = "*.hl7", bool recursive = false, CancellationToken cancellationToken = default)
    {
        string root = Path.GetFullPath(sourceDirectory);
        var targets = destinations.ToList();
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Source folder not found: {sourceDirectory}");
        // A destination inside the source folder: its files have been delivered already. Sending them again would nest them deeper each time.
        // Either path can lead there through a link, so what counts is where they really are.
        string realRoot = WithSeparator(Sources.FolderFiles.RealPath(root));
        // A share with an account of its own is not looked at before signing in: Windows would connect with the account this program
        // runs as, and allows only one account per server name.
        var delivered = targets.Select(d => WithSeparator(d.Credential is null ? Sources.FolderFiles.RealPath(d.Path) : Path.GetFullPath(d.Path)))
            .Where(d => !realRoot.StartsWith(d, PathComparison) && (_options.FollowSymbolicLinks || d.StartsWith(realRoot, PathComparison))).ToList();
        var realFolders = new Dictionary<string, string>(StringComparer.Ordinal);
        bool IsDelivered(string file)
        {
            if (delivered.Count == 0) return false;
            string folder = Path.GetDirectoryName(file)!;
            if (!realFolders.TryGetValue(folder, out string? real)) realFolders[folder] = real = WithSeparator(Sources.FolderFiles.RealPath(folder));
            return delivered.Exists(d => real.StartsWith(d, PathComparison));
        }

        var listed = Sources.FolderFiles.List(root, searchPattern, recursive, _options.FollowSymbolicLinks)
            .Where(f => f.Error is not null || !f.Path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            .Where(f => !IsDelivered(f.Path))
            .ToList();
        // Asks the file system about each file, which takes long on a network share when it is done one by one.
        if (_options.MinFileAge > TimeSpan.Zero)
            listed = [.. listed.AsParallel().WithDegreeOfParallelism(Math.Min(_options.MaxConcurrentTransfers, 512))
                .Where(f => f.Error is not null || !Sources.FolderFiles.IsTooNew(f.Path, _options.MinFileAge))];
        var files = listed
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(f => (f.Path, Path.GetDirectoryName(Path.GetRelativePath(root, f.Path)) ?? string.Empty, f.Error))
            .ToList(); // listed now, so a folder that cannot be read is reported before anything is sent

        string? linkFreeRoot = _options.FollowSymbolicLinks ? null : root;
        return TransferCoreAsync(files, CreateDestinations(targets, linkFreeRoot), cancellationToken, sourceRoot: linkFreeRoot);
    }

    private static string WithSeparator(string folder) => Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Sends files to custom destinations (e.g. your own SFTP implementation).</summary>
    public Task<TransferReport> TransferFilesAsync(IEnumerable<string> sourceFiles, IReadOnlyList<ITransferDestination> destinations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destinations);
        if (destinations.Count == 0) throw new ArgumentException("At least one destination is required.", nameof(destinations));
        return TransferCoreAsync(sourceFiles.Select(f => (Path.GetFullPath(f), string.Empty, (string?)null)), destinations, cancellationToken, disposeDestinations: false);
    }

    /// <param name="destinations">The folders.</param>
    /// <param name="sourceRoot">The folder the files are listed from, when links inside it must not be followed.</param>
    internal List<ITransferDestination> CreateDestinations(IEnumerable<TransferDestination> destinations, string? sourceRoot = null)
    {
        var list = destinations.Select(d => (ITransferDestination)new FileSystemDestination(d, _options) { SourceRoot = sourceRoot }).ToList();
        if (list.Count == 0) throw new ArgumentException("At least one destination is required.", nameof(destinations));
        return list;
    }

    private async Task<TransferReport> TransferCoreAsync(IEnumerable<(string File, string RelativeFolder, string? Error)> files,
        IReadOnlyList<ITransferDestination> destinations, CancellationToken ct, bool disposeDestinations = true, string? sourceRoot = null)
    {
        var sw = Stopwatch.StartNew();
        var audit = new AuditWriter(_options.Audit, AuditWriter.NewRunId());
        var results = new ConcurrentBag<(long Order, TransferResult Result)>();
        try
        {
            // With Overwrite, two source files with the same name would replace each other at the destination, and Move
            // would then delete both. The first keeps the name; the others are reported as failed and left alone.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var indexed = files.Select((f, i) => (f.File, f.RelativeFolder, Index: (long)i, Refusal: f.Error
                ?? (!names.Add(Path.Combine(f.RelativeFolder, Path.GetFileName(f.File))) && _options.OverwritePolicy == OverwritePolicy.Overwrite
                    ? "Another file in this transfer has the same name and would be overwritten." : null)));
            await Parallel.ForEachAsync(indexed,
                new ParallelOptions { MaxDegreeOfParallelism = _options.MaxConcurrentTransfers, CancellationToken = ct },
                async (item, token) =>
                {
                    var fileResults = await BlockingThreads.RunAsync(_options.MaxConcurrentTransfers,
                        () => SendToAllAsync(item.File, item.RelativeFolder, destinations, token, audit, item.Refusal, sourceRoot)).ConfigureAwait(false);
                    for (int d = 0; d < fileResults.Count; d++)
                        results.Add((item.Index * destinations.Count + d, fileResults[d]));
                }).ConfigureAwait(false);
        }
        finally
        {
            if (disposeDestinations)
            {
                foreach (var d in destinations) d.Dispose();
            }
        }
        return new TransferReport(results.OrderBy(r => r.Order).Select(r => r.Result).ToList(), sw.Elapsed, audit.RunId, audit.Failures);
    }

    /// <summary>
    /// Sends one file to every destination; in Move mode deletes the source only if every destination received it. A file
    /// that was skipped has not been delivered, so its source is kept.
    /// </summary>
    internal async Task<IReadOnlyList<TransferResult>> SendToAllAsync(string file, string relativeFolder,
        IReadOnlyList<ITransferDestination> destinations, CancellationToken ct, AuditWriter? audit = null, string? refusal = null, string? sourceRoot = null)
    {
        bool move = _options.Mode == TransferMode.Move;
        var before = move ? Fingerprint(file) : default;
        var list = new List<TransferResult>(destinations.Count);
        foreach (var d in destinations)
        {
            TransferResult r;
            try
            {
                r = refusal is null
                    ? await d.SendAsync(file, relativeFolder, ct).ConfigureAwait(false)
                    : new(file, d.Name, TransferStatus.Failed, Error: refusal);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                // A custom destination threw: that file failed, the others carry on.
                r = new(file, d.Name, TransferStatus.Failed, Error: $"The destination failed with {ex.GetType().Name}.");
            }
            list.Add(r);
            audit?.Write(new Hl7AuditEvent
            {
                Type = Hl7AuditEventType.FileTransferred,
                Outcome = r.Status.ToString(),
                File = r.SourceFile,
                Destination = r.DestinationFile ?? r.Destination,
                Sha256 = r.Sha256,
                Detail = r.Error,
                Counts = new Dictionary<string, long> { ["attempts"] = r.Attempts },
            });
        }

        if (move && list.Count > 0 && list.TrueForAll(r => r.Succeeded))
        {
            try
            {
                // Opening it again fails if a program has opened it for writing since.
                (long, DateTime) now;
                var source = Sources.SafeRead.Open(file, sourceRoot);
                await using (source.ConfigureAwait(false)) now = Fingerprint(source);
                // Compared with the file as each destination got it. It may have been finished only after "before" was read.
                if (list.Exists(r => r.Copied is { } copied ? copied != now : Fingerprint(file) != before))
                    throw new IOException("it changed while it was being copied.");
                // A folder on the way may have been swapped for a link since the copy: never delete through it.
                SafeFile.Delete(file, () => SafeFile.WhenFree(() =>
                {
                    if (sourceRoot is null) File.Delete(file);
                    else NativeFiles.DeleteBeneath(sourceRoot, file);
                }, file));
                audit?.Write(new Hl7AuditEvent { Type = Hl7AuditEventType.SourceFileDeleted, Outcome = "Deleted", File = file });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                list = list.Select(r => r with { Error = $"Copied, but the source file could not be deleted: {ex.Message}" }).ToList();
                audit?.Write(new Hl7AuditEvent { Type = Hl7AuditEventType.SourceFileDeleted, Outcome = "Failed", File = file, Detail = ex.GetType().Name });
            }
        }
        return list;
    }

    private static (long, DateTime) Fingerprint(string file)
    {
        var info = new FileInfo(file);
        return info.Exists ? (info.Length, info.LastWriteTimeUtc) : default;
    }

    internal static (long Length, DateTime Date) Fingerprint(FileStream file) => (file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle));
}

/// <summary>Delivers files to a local folder, a Windows UNC share, or a share mounted on Linux.</summary>
public sealed class FileSystemDestination : ITransferDestination
{
    private const int BufferSize = 1024 * 1024; // on a network share each piece waits for an answer, so not too small

    private readonly TransferDestination _destination;
    private readonly TransferOptions _options;
    private readonly Lock _connectLock = new();
    // Typed as IDisposable on purpose: NetworkShareConnection is Windows-only.
#pragma warning disable CA1859
    private IDisposable? _connection;
#pragma warning restore CA1859
    private bool _connected;

    public FileSystemDestination(TransferDestination destination, TransferOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination.Path);
        _destination = destination;
        _options = options ?? new TransferOptions();
    }

    public string Name => _destination.Path;

    /// <summary>Set for folder transfers: links found in this folder must not be followed.</summary>
    internal string? SourceRoot { get; init; }

    public async Task<TransferResult> SendAsync(string sourceFile, string relativeFolder, CancellationToken cancellationToken)
    {
        int attempts = 0;
        string? lastError = null;
        long maxAttempts = _options.RetryCount + 1L;

        while (attempts < maxAttempts)
        {
            attempts++;
            string? temp = null;
            try
            {
                EnsureConnected();
                string dir = string.IsNullOrEmpty(relativeFolder) ? _destination.Path : Path.Combine(_destination.Path, relativeFolder);
                SafeFile.CreateDirectory(dir, _options.Permissions);
                string target = Path.Combine(dir, Path.GetFileName(sourceFile));

                // With the other policies the file is sent whether there is one or not.
                if (_options.OverwritePolicy is OverwritePolicy.Skip or OverwritePolicy.Fail && File.Exists(target))
                {
                    var status = _options.OverwritePolicy == OverwritePolicy.Skip ? TransferStatus.Skipped : TransferStatus.Failed;
                    return new(sourceFile, Name, status, target, attempts, "A file with the same name already exists.");
                }

                temp = SafeFile.TempPathFor(target);
                var (hash, copied) = await CopyWithHashAsync(sourceFile, SourceRoot, temp, _options.Permissions, cancellationToken).ConfigureAwait(false);

                // The temp file has a random name, so if it can also be seen in the source file's folder, they are the same
                // folder (however the two paths are written). Moving a file onto itself would end by deleting it.
                if (_options.Mode == TransferMode.Move && File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sourceFile))!, Path.GetFileName(temp))))
                    return new(sourceFile, Name, TransferStatus.Failed, null, attempts, "The destination is the folder the file is already in.");

                if (_options.VerifyChecksum)
                {
                    string copyHash = await HashFileAsync(temp, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(hash, copyHash, StringComparison.Ordinal))
                        throw new IOException("The copy's SHA-256 checksum does not match the source.");
                }
                if (_options.PreserveTimestamps) File.SetLastWriteTimeUtc(temp, copied.Date);

                string? final;
                try
                {
                    final = SafeFile.CommitTemp(temp, target, _options.OverwritePolicy);
                    if (final is not null) temp = null; // renamed, so there is nothing to delete
                }
                catch (IOException) when (_options.OverwritePolicy == OverwritePolicy.Fail && File.Exists(target))
                {
                    return new(sourceFile, Name, TransferStatus.Failed, target, attempts, "A file with the same name already exists.");
                }
                return final is null
                    ? new(sourceFile, Name, TransferStatus.Skipped, target, attempts, "A file with the same name already exists.")
                    : new(sourceFile, Name, TransferStatus.Succeeded, final, attempts, Sha256: hash) { Copied = copied };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsPermanent(ex))
            {
                return new(sourceFile, Name, TransferStatus.Failed, null, attempts, ex.Message);
            }
            catch (IOException ex)
            {
                lastError = ex.Message;
                if (attempts < maxAttempts)
                {
                    await Task.Delay(_options.DelayAfter(attempts), cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                if (temp is not null) SafeFile.TryDelete(temp);
            }
        }
        return new(sourceFile, Name, TransferStatus.Failed, null, attempts, lastError);
    }

    // Errors that retrying will not fix. Other I/O errors (including "network path not found",
    // which surfaces as DirectoryNotFoundException or IOException) are retried.
    private static bool IsPermanent(Exception ex) =>
        ex is FileNotFoundException or UnauthorizedAccessException or PlatformNotSupportedException
            or ArgumentException or NotSupportedException or System.Security.SecurityException or Hl7Exception
            or System.ComponentModel.Win32Exception;

    private void EnsureConnected()
    {
        if (_connected || _destination.Credential is null) return;
        lock (_connectLock)
        {
            if (_connected) return;
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException(
                    "Connecting to a share with a user name and password is only supported on Windows. " +
                    "On Linux, mount the share with the operating system and use the mounted folder path.");
            if (!NetworkPaths.IsUncPath(_destination.Path))
                throw new ArgumentException("A credential can only be used with a network share path such as \\\\server\\share.");
            _connection = NetworkShareConnection.Connect(_destination.Path, _destination.Credential);
            _connected = true;
        }
    }

    /// <summary>
    /// Copies a file. Returns its hash, and its length and date, taken from the file that was copied: by its name it could be another one by
    /// now, or none, and .NET dates a missing file in 1601, so the clean-up would delete the copy as very old.
    /// </summary>
    private static async Task<(string Hash, (long Length, DateTime Date) Copied)> CopyWithHashAsync(string source, string? sourceRoot, string temp, FilePermissions permissions, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var input = Sources.SafeRead.Open(source, sourceRoot, out var date);
        (long Length, DateTime Date) copied = (0, date);
        await using (input.ConfigureAwait(false))
        {
            var output = SafeFile.CreateNew(temp, permissions, bufferSize: 0);
            await using (output.ConfigureAwait(false))
            {
                copied.Length = await HashAsync(input, hash, output, ct).ConfigureAwait(false);
                if (Sources.SafeRead.HasChanged(input, copied.Length, copied.Date)) throw new IOException("The file was changed while it was being copied.");
                SafeFile.FlushToDisk(output, copied.Length);
            }
        }
        return (Convert.ToHexString(hash.GetHashAndReset()), copied);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            await HashAsync(stream, hash, null, ct).ConfigureAwait(false);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Hashes the rest of a file and, when there is an output, copies it there. Returns the number of bytes.</summary>
    private static async Task<long> HashAsync(FileStream input, IncrementalHash hash, FileStream? output, CancellationToken ct)
    {
        // Most files are far smaller than the buffer. One byte more than the file, so that its end is found with one more read.
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(input.Length + 1, 1, BufferSize));
        try
        {
            long length = 0;
            int read;
            while ((read = await Sources.SafeRead.ReadAsync(input, buffer, ct).ConfigureAwait(false)) > 0)
            {
                length += read;
                hash.AppendData(buffer, 0, read);
                if (output is not null) await SafeFile.WriteAsync(output, buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            return length;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true); // it held patient data, and others will use it
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
        _connected = false; // connect again if it is used again
    }
}
