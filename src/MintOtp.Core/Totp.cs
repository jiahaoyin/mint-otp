using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace MintOtp.Core;

public static class Totp
{
    public static string Generate(TotpProfile profile, DateTimeOffset now)
    {
        Validate(profile);
        long timestamp = now.ToUnixTimeSeconds();
        if (timestamp < 0)
            throw new ArgumentOutOfRangeException(nameof(now), "系统时间不能早于 Unix 时间起点。");

        byte[] key = Base32Codec.Decode(profile.Secret);
        byte[] hash = [];
        try
        {
            Span<byte> counter = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(counter, (ulong)(timestamp / profile.Period));
            hash = CanonicalAlgorithm(profile.Algorithm) switch
            {
                "SHA1" => HMACSHA1.HashData(key, counter),
                "SHA256" => HMACSHA256.HashData(key, counter),
                "SHA512" => HMACSHA512.HashData(key, counter),
                _ => throw new ArgumentException("不支持的 TOTP 算法。", nameof(profile))
            };
            int offset = hash[^1] & 0x0f;
            uint truncated = BinaryPrimitives.ReadUInt32BigEndian(hash.AsSpan(offset, 4)) & 0x7fff_ffff;
            uint divisor = profile.Digits == 8 ? 100_000_000u : 1_000_000u;
            return (truncated % divisor).ToString(new string('0', profile.Digits), CultureInfo.InvariantCulture);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    public static int SecondsRemaining(TotpProfile profile, DateTimeOffset now)
    {
        Validate(profile);
        long timestamp = now.ToUnixTimeSeconds();
        if (timestamp < 0)
            throw new ArgumentOutOfRangeException(nameof(now));
        return profile.Period - (int)(timestamp % profile.Period);
    }

    public static string CanonicalAlgorithm(string algorithm)
    {
        if (algorithm is null) throw new ArgumentException("TOTP 算法不能为空。", nameof(algorithm));
        string value = algorithm.Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        return value is "SHA1" or "SHA256" or "SHA512"
            ? value : throw new ArgumentException("仅支持 SHA1、SHA256、SHA512。", nameof(algorithm));
    }

    public static void Validate(TotpProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Digits is not (6 or 8))
            throw new ArgumentException("验证码位数只能为 6 或 8。", nameof(profile));
        if (profile.Period is < 15 or > 120)
            throw new ArgumentException("验证码周期必须在 15–120 秒之间。", nameof(profile));
        _ = CanonicalAlgorithm(profile.Algorithm);
    }
}
