using System.Security.Cryptography;

namespace MintOtp.Core;

public static class RandomPasswordGenerator
{
    // Exclude 0/O/o, 1/I/i/L/l, 2/Z/z, 5/S/s, 8/B, 6/G and 9/q/g.
    public const string Digits = "347";
    public const string Uppercase = "ACDEFHJKMNPQRTUVWXY";
    public const string Lowercase = "abcdefhjkmnprtuvwxy";
    public const string Symbols = "!@#$%&*_-+=?";
    public const string Alphabet = Digits + Uppercase + Lowercase + Symbols;
    public const int MinimumLength = 9;
    public const int MaximumLength = 16;

    public static string Generate()
    {
        // Uniformly sample from the allowed alphabet, rejecting missing categories.
        int length = RandomNumberGenerator.GetInt32(MinimumLength, MaximumLength + 1);
        Span<char> result = stackalloc char[length];
        do
        {
            for (int i = 0; i < result.Length; i++)
                result[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        } while (!HasCategory(result, Digits) || !HasCategory(result, Uppercase) ||
                 !HasCategory(result, Lowercase) || !HasCategory(result, Symbols));
        return new string(result);
    }

    private static bool HasCategory(ReadOnlySpan<char> value, string category)
    {
        foreach (char c in value) if (category.Contains(c)) return true;
        return false;
    }

    public static ParsedAccount OnRecognition(ParsedAccount account) =>
        account with { GeneratedPassword = account.Otp is null ? null : Generate() };
}
