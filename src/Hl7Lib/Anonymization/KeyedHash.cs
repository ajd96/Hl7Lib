using System.Security.Cryptography;
using System.Text;

namespace Hl7Lib.Anonymization;

/// <summary>
/// HMAC-SHA256 with one key, for one message at a time (not thread-safe). A message needs a hundred or more, and setting
/// up the key again for each takes longer than the hash itself.
/// </summary>
internal sealed class KeyedHash(byte[] key) : IDisposable
{
    public const int Size = HMACSHA256.HashSizeInBytes;

    private readonly IncrementalHash _hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);

    /// <summary>The hash of the three texts, with a separator between them.</summary>
    public void Compute(ReadOnlySpan<char> purpose, ReadOnlySpan<char> context, ReadOnlySpan<char> value, Span<byte> hash)
    {
        const byte separator = 0x1F;
        int longest = Encoding.UTF8.GetMaxByteCount(purpose.Length + context.Length + value.Length) + 2;
        Span<byte> bytes = longest <= 1024 ? stackalloc byte[1024] : new byte[longest];
        int length = Encoding.UTF8.GetBytes(purpose, bytes);
        bytes[length++] = separator;
        length += Encoding.UTF8.GetBytes(context, bytes[length..]);
        bytes[length++] = separator;
        length += Encoding.UTF8.GetBytes(value, bytes[length..]);
        _hmac.AppendData(bytes[..length]);
        _hmac.GetHashAndReset(hash);
    }

    public void Dispose() => _hmac.Dispose();
}
