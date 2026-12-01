using System.Security.Cryptography;

namespace MintOtp.Core;

/// <summary>Strict RFC 4648 Base32; whitespace and unpadded input are supported.</summary>
public static class Base32Codec
{
    public static string Normalize(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return string.Concat(input.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();
    }

    public static byte[] Decode(string input)
    {
        string normalized = Normalize(input);
        if (normalized.Length == 0)
            throw new FormatException("2FA 密钥不能为空。");
        if (normalized.Length > 8192)
            throw new FormatException("2FA 密钥过长。");

        int paddingStart = normalized.IndexOf('=');
        int dataLength = paddingStart < 0 ? normalized.Length : paddingStart;
        int remainder = dataLength % 8;
        int requiredPadding = remainder switch { 0 => 0, 2 => 6, 4 => 4, 5 => 3, 7 => 1, _ => -1 };
        if (requiredPadding < 0 || dataLength == 0)
            throw new FormatException("2FA 密钥的 Base32 长度无效。");
        if (paddingStart >= 0 &&
            (normalized.Length % 8 != 0 || normalized.Length - dataLength != requiredPadding ||
             normalized.AsSpan(paddingStart).ContainsAnyExcept('=')))
            throw new FormatException("2FA 密钥的 Base32 填充无效。");

        byte[] result = new byte[dataLength * 5 / 8];
        int buffer = 0, bits = 0, position = 0;
        try
        {
            for (int i = 0; i < dataLength; i++)
            {
                char c = normalized[i];
                int value = c is >= 'A' and <= 'Z' ? c - 'A' : c is >= '2' and <= '7' ? c - '2' + 26 : -1;
                if (value < 0)
                    throw new FormatException("2FA 密钥包含无效字符；Base32 仅允许 A–Z、2–7。");
                buffer = (buffer << 5) | value;
                bits += 5;
                if (bits >= 8)
                {
                    bits -= 8;
                    result[position++] = (byte)(buffer >> bits);
                    buffer &= (1 << bits) - 1;
                }
            }
            if (buffer != 0)
                throw new FormatException("2FA 密钥的 Base32 尾部比特无效。");
            return result;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(result);
            throw;
        }
    }
}
