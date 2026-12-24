using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;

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

    public static string Map(KeyedHash hash, string purpose, string value)
    {
        // Letters and digits outside ASCII have no fixed-size alphabet to map within, and very long values are not
        // identifiers; replace those completely.
        Span<byte> mac = stackalloc byte[KeyedHash.Size];
        if (value.Length > MaxLength || !System.Text.Ascii.IsValid(value))
        {
            hash.Compute(purpose, "long", value, mac);
            return "X" + Convert.ToHexString(mac[..12]);
        }

        // The number of the round (one digit), a separator and the shape.
        Span<char> context = stackalloc char[2 + value.Length];
        Span<int> positions = stackalloc int[value.Length];
        context[1] = '\u001f';
        int count = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            context[i + 2] = char.IsAsciiDigit(c) ? '9' : char.IsAsciiLetterUpper(c) ? 'A' : char.IsAsciiLetterLower(c) ? 'a' : c;
            if (char.IsAsciiLetterOrDigit(c)) positions[count++] = i;
        }
        positions = positions[..count];

        int half = count / 2;
        Span<char> result = stackalloc char[value.Length];
        value.CopyTo(result);
        Span<char> digits = stackalloc char[MaxLength * 2]; // more than half a value can give

        // Half an identifier of the usual length fits in a 64-bit number, which is much faster to work with than a BigInteger.
        if (count - half <= MaxSmall)
        {
            var (left, leftSize) = ReadSmall(value, positions[..half]);
            var (right, rightSize) = ReadSmall(value, positions[half..]);
            for (int round = 0; round < Rounds; round++)
            {
                context[0] = (char)('0' + round);
                (round % 2 == 0 ? left : right).TryFormat(digits, out int length, default, CultureInfo.InvariantCulture);
                hash.Compute(purpose, context, digits[..length], mac);
                if (round % 2 == 0) right = AddModulo(right, mac, rightSize);
                else left = AddModulo(left, mac, leftSize);
            }
            Write(result, positions[..half], left);
            Write(result, positions[half..], right);
        }
        else
        {
            var (left, leftSize) = Read(value, positions[..half]);
            var (right, rightSize) = Read(value, positions[half..]);
            for (int round = 0; round < Rounds; round++)
            {
                context[0] = (char)('0' + round);
                (round % 2 == 0 ? left : right).TryFormat(digits, out int length, default, CultureInfo.InvariantCulture);
                hash.Compute(purpose, context, digits[..length], mac);
                if (round % 2 == 0) right = (right + new BigInteger(mac, isUnsigned: true)) % rightSize;
                else left = (left + new BigInteger(mac, isUnsigned: true)) % leftSize;
            }
            Write(result, positions[..half], left);
            Write(result, positions[half..], right);
        }
        return result.ToString();
    }

    /// <summary>The most letters and digits that always fit in 63 bits: 26 to the power of 13.</summary>
    private const int MaxSmall = 13;

    /// <summary>A number plus a hash, read as a 256-bit number with its lowest byte first, modulo a size below 2 to the power of 63.</summary>
    private static ulong AddModulo(ulong number, ReadOnlySpan<byte> mac, ulong size)
    {
        ulong rest = 0;
        for (int at = mac.Length - sizeof(ulong); at >= 0; at -= sizeof(ulong))
            rest = (ulong)(new UInt128(rest, BinaryPrimitives.ReadUInt64LittleEndian(mac[at..])) % size);
        return (number + rest) % size;
    }

    private static int Radix(char c) => char.IsAsciiDigit(c) ? 10 : 26;

    private static char Zero(char c) => char.IsAsciiDigit(c) ? '0' : char.IsAsciiLetterUpper(c) ? 'A' : 'a';

    private static (BigInteger Number, BigInteger Size) Read(string value, ReadOnlySpan<int> positions)
    {
        BigInteger number = 0, size = 1;
        foreach (int at in positions)
        {
            char c = value[at];
            number = number * Radix(c) + (c - Zero(c));
            size *= Radix(c);
        }
        return (number, size);
    }

    private static (ulong Number, ulong Size) ReadSmall(string value, ReadOnlySpan<int> positions)
    {
        ulong number = 0, size = 1;
        foreach (int at in positions)
        {
            char c = value[at];
            number = number * (ulong)Radix(c) + (ulong)(c - Zero(c));
            size *= (ulong)Radix(c);
        }
        return (number, size);
    }

    private static void Write(Span<char> result, ReadOnlySpan<int> positions, BigInteger number)
    {
        for (int i = positions.Length - 1; i >= 0; i--)
        {
            char old = result[positions[i]];
            number = BigInteger.DivRem(number, Radix(old), out var digit);
            result[positions[i]] = (char)(Zero(old) + (int)digit);
        }
    }
}
