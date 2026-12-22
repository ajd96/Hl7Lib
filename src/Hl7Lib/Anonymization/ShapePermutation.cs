using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Hl7Lib.Anonymization;

/// <summary>
/// A keyed one-to-one mapping between values of the same shape (digits stay digits, letters stay letters, everything else
/// is unchanged). Being one-to-one, it never gives two different identifiers the same pseudonym, which would merge two
/// patients in the test data. It is a Feistel network with HMAC-SHA256 as the round function.
/// </summary>
internal static class ShapePermutation
{
    private const int Rounds = 10;
    private const int MaxLength = 64;

    public static string Map(byte[] key, string purpose, string value)
    {
        // Letters and digits outside ASCII have no fixed-size alphabet to map within, and very long values are not
        // identifiers; replace those completely.
        if (value.Length > MaxLength || value.Any(c => c > 127))
            return "X" + Convert.ToHexString(Mac(key, purpose, "long", value))[..24];

        var shape = new StringBuilder(value.Length);
        var positions = new List<int>(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            char kind = char.IsAsciiDigit(c) ? '9' : char.IsAsciiLetterUpper(c) ? 'A' : char.IsAsciiLetterLower(c) ? 'a' : c;
            shape.Append(kind);
            if (char.IsAsciiLetterOrDigit(c)) positions.Add(i);
        }

        int half = positions.Count / 2;
        var (left, leftSize) = Read(value, positions, 0, half);
        var (right, rightSize) = Read(value, positions, half, positions.Count);
        for (int round = 0; round < Rounds; round++)
        {
            if (round % 2 == 0) right = (right + Round(round, left)) % rightSize;
            else left = (left + Round(round, right)) % leftSize;
        }

        char[] result = value.ToCharArray();
        Write(result, positions, 0, half, left);
        Write(result, positions, half, positions.Count, right);
        return new string(result);

        BigInteger Round(int round, BigInteger other) =>
            new(Mac(key, purpose, $"{round}\u001f{shape}", other.ToString(System.Globalization.CultureInfo.InvariantCulture)), isUnsigned: true);
    }

    private static int Radix(char c) => char.IsAsciiDigit(c) ? 10 : 26;

    private static char Zero(char c) => char.IsAsciiDigit(c) ? '0' : char.IsAsciiLetterUpper(c) ? 'A' : 'a';

    private static (BigInteger Number, BigInteger Size) Read(string value, List<int> positions, int from, int to)
    {
        BigInteger number = 0, size = 1;
        for (int i = from; i < to; i++)
        {
            char c = value[positions[i]];
            number = number * Radix(c) + (c - Zero(c));
            size *= Radix(c);
        }
        return (number, size);
    }

    private static void Write(char[] result, List<int> positions, int from, int to, BigInteger number)
    {
        for (int i = to - 1; i >= from; i--)
        {
            char old = result[positions[i]];
            number = BigInteger.DivRem(number, Radix(old), out var digit);
            result[positions[i]] = (char)(Zero(old) + (int)digit);
        }
    }

    public static byte[] Mac(byte[] key, string purpose, string context, string value) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{purpose}\u001f{context}\u001f{value}"));
}
