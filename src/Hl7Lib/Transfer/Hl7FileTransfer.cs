using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Hl7Lib.Audit;
using Hl7Lib.Output;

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
/// Copies or moves completed <c>.hl7</c> files to one or more local or network folders, on Windows, macOS and Linux.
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
        TransferCoreAsync(sourceFiles.Select(f => (Path.GetFullPath(f), string.Empty)), CreateDestinations(destinations), cancellationToken);

    /// <summary>
    /// Sends every matching file in a folder to one or more destinations. With <paramref name="recursive"/>,
    /// the sub-folder structure is recreated at each destination.
    /// </summary>
    public Task<TransferReport> TransferFolderAsync(string sourceDirectory, IEnumerable<TransferDestination> destinations,
        string searchPattern = "*.hl7", bool recursive = false, CancellationToken cancellationToken = default)
    {
        string root = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Source folder not found: {sourceDirectory}");

        var files = Directory.EnumerateFiles(root, searchPattern, Hl7Lib.Sources.Hl7Source.FolderEnumeration(recursive, _options.FollowSymbolicLinks))
        .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
        .Order(StringComparer.OrdinalIgnoreCase)
        .Select(f => (f, Path.GetDirectoryName(Path.GetRelativePath(root, f)) ?? string.Empty));

        return TransferCoreAsync(files, CreateDestinations(destinations), cancellationToken);
    }

    /// <summary>Sends files to custom destinations (e.g. your own SFTP implementation).</summary>
    public Task<TransferReport> TransferFilesAsync(IEnumerable<string> sourceFiles, IReadOnlyList<ITransferDestination> destinations,
        CancellationToken cancellationToken = default) =>
        TransferCoreAsync(sourceFiles.Select(f => (Path.GetFullPath(f), string.Empty)), destinations, cancellationToken, disposeDestinations: false);

    internal List<ITransferDestination> CreateDestinations(IEnumerable<TransferDestination> destinations)
    {
        var list = destinations.Select(d => (ITransferDestination)new FileSystemDestination(d, _options)).ToList();
        if (list.Count == 0) throw new ArgumentException("At least one destination is required.", nameof(destinations));
        return list;
    }

    private async Task<TransferReport> TransferCoreAsync(IEnumerable<(string File, string RelativeFolder)> files,
        IReadOnlyList<ITransferDestination> destinations, CancellationToken ct, bool disposeDestinations = true)
    {
        var sw = Stopwatch.StartNew();
        var audit = new AuditWriter(_options.Audit, AuditWriter.NewRunId());
        var results = new ConcurrentBag<(long Order, TransferResult Result)>();
        try
        {
            var indexed = files.Select((f, i) => (f.File, f.RelativeFolder, Index: (long)i));
            await Parallel.ForEachAsync(indexed,
                new ParallelOptions { MaxDegreeOfParallelism = _options.MaxConcurrentTransfers, CancellationToken = ct },
                async (item, token) =>
                {
                    var fileResults = await SendToAllAsync(item.File, item.RelativeFolder, destinations, token, audit).ConfigureAwait(false);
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

    /// <summary>Sends one file to every destination; in Move mode deletes the source only if all succeeded.</summary>
    internal async Task<IReadOnlyList<TransferResult>> SendToAllAsync(string file, string relativeFolder,
        IReadOnlyList<ITransferDestination> destinations, CancellationToken ct, AuditWriter? audit = null)
    {
        var list = new List<TransferResult>(destinations.Count);
        foreach (var d in destinations)
        {
            var r = await d.SendAsync(file, relativeFolder, ct).ConfigureAwait(false);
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

        if (_options.Mode == TransferMode.Move && list.All(r => r.Status != TransferStatus.Failed))
        {
            try
            {
                File.Delete(file);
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
}

/// <summary>Delivers files to a local folder, a Windows UNC share, or a share mounted on macOS/Linux.</summary>
public sealed class FileSystemDestination : ITransferDestination
{
    private const int BufferSize = 128 * 1024;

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

    public async Task<TransferResult> SendAsync(string sourceFile, string relativeFolder, CancellationToken cancellationToken)
    {
        int attempts = 0;
        string? lastError = null;
        int maxAttempts = _options.RetryCount + 1;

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

                if (File.Exists(target))
                {
                    if (_options.OverwritePolicy == OverwritePolicy.Skip)
                        return new(sourceFile, Name, TransferStatus.Skipped, target, attempts, "A file with the same name already exists.");
                    if (_options.OverwritePolicy == OverwritePolicy.Fail)
                        return new(sourceFile, Name, TransferStatus.Failed, target, attempts, "A file with the same name already exists.");
                }

                temp = SafeFile.TempPathFor(target);
                string hash = await CopyWithHashAsync(sourceFile, temp, _options.Permissions, cancellationToken).ConfigureAwait(false);

                if (_options.VerifyChecksum)
                {
                    string copyHash = await HashFileAsync(temp, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(hash, copyHash, StringComparison.Ordinal))
                        throw new IOException("The copy's SHA-256 checksum does not match the source.");
                }
                if (_options.PreserveTimestamps)
                    File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(sourceFile));

                string? final;
                try
                {
                    final = SafeFile.CommitTemp(temp, target, _options.OverwritePolicy);
                }
                catch (IOException) when (_options.OverwritePolicy == OverwritePolicy.Fail && File.Exists(target))
                {
                    return new(sourceFile, Name, TransferStatus.Failed, target, attempts, "A file with the same name already exists.");
                }
                return final is null
                    ? new(sourceFile, Name, TransferStatus.Skipped, target, attempts, "A file with the same name already exists.")
                    : new(sourceFile, Name, TransferStatus.Succeeded, final, attempts, Sha256: hash);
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
                    var delay = _options.RetryDelay * Math.Pow(2, attempts - 1);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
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
                    "On macOS and Linux, mount the share with the operating system and use the mounted folder path.");
            if (!NetworkPaths.IsUncPath(_destination.Path))
                throw new ArgumentException("A credential can only be used with a network share path such as \\\\server\\share.");
            _connection = NetworkShareConnection.Connect(_destination.Path, _destination.Credential);
            _connected = true;
        }
    }

    private static async Task<string> CopyWithHashAsync(string source, string temp, FilePermissions permissions, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (input.ConfigureAwait(false))
        {
            var output = new FileStream(temp, SafeFile.NewFileOptions(permissions, BufferSize));
            await using (output.ConfigureAwait(false))
            {
                byte[] buffer = new byte[BufferSize];
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
                await output.FlushAsync(ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }
}
