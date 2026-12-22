namespace Hl7Lib.Anonymization;

/// <summary>Recognises SNOMED CT identifiers by their structure and Verhoeff check digit.</summary>
internal static class SnomedId
{
    // Multiplication in the dihedral group D5.
    private static readonly byte[][] Multiply =
    [
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9], [1, 2, 3, 4, 0, 6, 7, 8, 9, 5], [2, 3, 4, 0, 1, 7, 8, 9, 5, 6], [3, 4, 0, 1, 2, 8, 9, 5, 6, 7],
        [4, 0, 1, 2, 3, 9, 5, 6, 7, 8], [5, 9, 8, 7, 6, 0, 4, 3, 2, 1], [6, 5, 9, 8, 7, 1, 0, 4, 3, 2], [7, 6, 5, 9, 8, 2, 1, 0, 4, 3],
        [8, 7, 6, 5, 9, 3, 2, 1, 0, 4], [9, 8, 7, 6, 5, 4, 3, 2, 1, 0],
    ];

    private static readonly byte[][] Permute =
    [
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9], [1, 5, 7, 6, 2, 8, 3, 0, 9, 4], [5, 8, 0, 3, 7, 9, 6, 1, 4, 2], [8, 9, 1, 6, 0, 4, 3, 5, 2, 7],
        [9, 4, 5, 3, 1, 2, 6, 8, 7, 0], [4, 2, 8, 6, 5, 7, 3, 9, 0, 1], [2, 7, 9, 3, 8, 0, 6, 4, 1, 5], [7, 0, 4, 6, 9, 1, 3, 2, 5, 8],
    ];

    public static bool IsValid(string value)
    {
        if (value.Length is < 6 or > 18 || value[0] == '0' || !value.All(char.IsAsciiDigit)) return false;

        // The two digits before the check digit say what kind of identifier it is.
        if (value[^3] is not ('0' or '1') || value[^2] is not ('0' or '1' or '2')) return false;

        int check = 0;
        for (int i = 0; i < value.Length; i++) check = Multiply[check][Permute[i % 8][value[^(i + 1)] - '0']];
        return check == 0;
    }
}
