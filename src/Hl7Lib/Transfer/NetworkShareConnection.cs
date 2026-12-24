using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Hl7Lib.Transfer;

/// <summary>
/// A user name and password for a Windows network share. Load the password from a secure store
/// (Windows Credential Manager, Azure Key Vault, DPAPI-protected configuration...), never from source code.
/// </summary>
public sealed class NetworkShareCredential
{
    /// <param name="userName">The account, e.g. <c>DOMAIN\svc-hl7</c> or <c>svc-hl7@domain.local</c>.</param>
    /// <param name="password">The account password. It cannot be read back, so loggers and serialisers cannot write it out.</param>
    public NetworkShareCredential(string userName, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        ArgumentNullException.ThrowIfNull(password);
        (UserName, Password) = (userName, password);
    }

    public string UserName { get; }

    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal string Password { get; }

    public override string ToString() => $"NetworkShareCredential {{ UserName = {UserName} }}";
}

/// <summary>
/// Windows only: connects to a network share (<c>\\server\share</c>) with a specific account, and
/// disconnects when disposed (the last one, when the program has several to the same share). Use it when the application's own account cannot reach the share:
/// <code>
/// using var source = NetworkShareConnection.Connect(@"\\SERVER-A\HL7", credentialA);
/// using var target = NetworkShareConnection.Connect(@"\\SERVER-B\Inbound", credentialB);
/// // ... copy files ...
/// </code>
/// Windows makes the connection available to everything running under the same account, so keep its lifetime
/// short (a <c>using</c> block around the copy). Access does not end at once: Windows keeps the sign-in until the
/// share has been idle for a while.
/// On Linux, mount the share with the operating system (e.g. <c>mount -t cifs</c>) and use the mounted folder path instead.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NetworkShareConnection : IDisposable
{
    private const int ResourceTypeDisk = 1;
    private const int ErrorSessionCredentialConflict = 1219;
    private const int ErrorAlreadyAssigned = 85;
    private static readonly TimeSpan ConflictMayPass = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How many connections of this program use each share. Windows keeps only one per share and account, so closing it for
    /// one of them would cut off the others: it is closed with the last.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Uses> InUse = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Uses
    {
        public int Count { get; set; }
    }

    private readonly string _shareRoot;
    private int _disposed;

    private NetworkShareConnection(string shareRoot) => _shareRoot = shareRoot;

    /// <summary>The <c>\\server\share</c> part of the path that was connected.</summary>
    public string ShareRoot => _shareRoot;

    /// <summary>Connects to the share that contains <paramref name="uncPath"/>.</summary>
    public static NetworkShareConnection Connect(string uncPath, NetworkShareCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        string root = GetShareRoot(uncPath)
            ?? throw new ArgumentException($"'{uncPath}' is not a network share path such as \\\\server\\share.", nameof(uncPath));

        var resource = new NetResource { dwType = ResourceTypeDisk, lpRemoteName = root };
        var uses = InUse.GetOrAdd(root, _ => new Uses());
        int result;
        var clock = Stopwatch.StartNew();
        while (true)
        {
            lock (uses)
            {
                result = WNetAddConnection2(ref resource, credential.Password, credential.UserName, 0);
                if (result is 0 or ErrorAlreadyAssigned) uses.Count++;
            }
            // For some milliseconds after a wrong password, Windows 11 takes the right one for a second account.
            if (result != ErrorSessionCredentialConflict || clock.Elapsed > ConflictMayPass) break;
            Thread.Sleep(50);
        }
        if (result == ErrorSessionCredentialConflict)
            throw new Hl7Exception(
                $"Windows already has a connection to '{root}' using a different account (error 1219). " +
                "Windows allows only one account per server name: disconnect the other connection, or use the server's other DNS name " +
                "(not its IP address, which normally makes Windows fall back from Kerberos to the weaker NTLM sign-in).");
        if (result != 0 && result != ErrorAlreadyAssigned)
            throw new Win32Exception(result, $"Could not connect to '{root}': {new Win32Exception(result).Message}");

        return new NetworkShareConnection(root);
    }

    /// <summary>Returns <c>\\server\share</c> for a UNC path, or null if the path is not a UNC path.</summary>
    public static string? GetShareRoot(string path) => NetworkPaths.GetShareRoot(path);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var uses = InUse[_shareRoot];
        lock (uses)
        {
            if (--uses.Count > 0) return;
            Disconnect();
        }
    }

    private void Disconnect()
    {
        // Not forced: if another program (or this one) still has files open on the share, Windows keeps the
        // connection rather than breaking their work.
        _ = WNetCancelConnection2(_shareRoot, 0, false);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

#pragma warning disable SYSLIB1054 // Struct with strings: classic DllImport marshalling is simpler here.
    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetAddConnection2W")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WNetAddConnection2(ref NetResource netResource, string? password, string? userName, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetCancelConnection2W")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WNetCancelConnection2(string name, int flags, [MarshalAs(UnmanagedType.Bool)] bool force);
#pragma warning restore SYSLIB1054
}

/// <summary>Path helpers that behave the same on every OS.</summary>
public static class NetworkPaths
{
    /// <summary>True for Windows UNC paths such as <c>\\server\share\folder</c> (also accepts forward slashes).</summary>
    public static bool IsUncPath(string? path) =>
        path is { Length: > 2 } && (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
        && !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal);

    /// <summary>Returns <c>\\server\share</c> for a UNC path, or null.</summary>
    public static string? GetShareRoot(string? path)
    {
        if (!IsUncPath(path)) return null;
        string[] parts = path![2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}" : null;
    }
}
