using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MintOtp.Core;

public static partial class ClipboardParser
{
    public const int MaximumInputBytes = 128 * 1024;
    public const int MaximumLines = 1000;

    [GeneratedRegex(@"-{3,}|\t", RegexOptions.CultureInvariant)]
    private static partial Regex Delimiter();

    [GeneratedRegex(@"[A-Za-z0-9._%+]+(?:-[A-Za-z0-9._%+]+)*@[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*(?:\.[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*)*?\.[A-Za-z]{2,}(?=$|[-\s])", RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    [GeneratedRegex(@"^(邮箱|邮件|email|e-mail|账号|account|用户名|username|密码|password|pass|pwd|2fa|totp|secret|密钥)\s*[:：=]\s*(.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FieldLabel();

    [GeneratedRegex(@"^(?:2FA|TOTP|secret|密钥)\s*[:：=]\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretLabel();

    public static ParseResult Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Failure("剪贴板里还没有可解析的文字。");
        if (text.Length > MaximumInputBytes || Encoding.UTF8.GetByteCount(text) > MaximumInputBytes)
            return Failure("内容超过 128 KiB，请分批粘贴。");

        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        if (lines.Length > MaximumLines)
            return Failure("内容超过 1000 行，请分批粘贴。");

        var accounts = new List<ParsedAccount>();
        string? firstError = null;
        foreach (string source in lines)
        {
            if (string.IsNullOrWhiteSpace(source)) continue;
            string line = source.Trim();
            // Provisioning URIs and arbitrary web URLs must keep their hyphens intact.
            if (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                firstError ??= "未识别到有效的 2FA 内容。";
                continue;
            }

            if (!line.StartsWith("otpauth:", StringComparison.OrdinalIgnoreCase) &&
                TryParseFields(source, out var row))
            {
                accounts.Add(row!);
                continue;
            }

            string? standaloneError = null;
            if (!source.Contains('\t') && TryParseOtp(line, "", out var standaloneProfile, out var standaloneCode, out standaloneError))
            {
                var displayFields = new List<ParsedField>();
                if (standaloneProfile?.Label is { Length: > 0 } label)
                    displayFields.Add(new ParsedField("账号 / 邮箱", label));
                displayFields.Add(new ParsedField(standaloneProfile is null ? "验证码" : "2FA 密钥", standaloneProfile?.Secret ?? standaloneCode!));
                if (line.StartsWith("otpauth:", StringComparison.OrdinalIgnoreCase))
                    displayFields.Add(new ParsedField("2FA 链接", line));
                accounts.Add(new ParsedAccount(standaloneProfile?.Label ?? "", "", standaloneProfile, [], standaloneCode, source) { Fields = displayFields.AsReadOnly() });
                continue;
            }
            if (line.StartsWith("otpauth:", StringComparison.OrdinalIgnoreCase) &&
                TryParseFields(source, out var uriRow) && (uriRow!.Otp is not null || uriRow.StaticCode is not null))
            {
                accounts.Add(uriRow);
                continue;
            }
            firstError ??= standaloneError;
        }

        return accounts.Count > 0
            ? new ParseResult(accounts.AsReadOnly(), null, true)
            : Failure(firstError ?? "未识别到有效的 2FA 密钥或账号资料。");
    }

    private static bool TryParseFields(string source, out ParsedAccount? account)
    {
        account = null;
        string[] fields = Tokenize(source);
        if (fields.Length < 2) return false;
        var profiles = new TotpProfile?[fields.Length];
        var codes = new string?[fields.Length];
        var labels = new string[fields.Length];
        var values = new string[fields.Length];
        var emails = new bool[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            var labeled = FieldLabel().Match(fields[i]);
            labels[i] = labeled.Success ? labeled.Groups[1].Value.ToLowerInvariant() : "";
            values[i] = labeled.Success ? labeled.Groups[2].Value.Trim() : fields[i];
            var email = Email().Match(values[i]);
            emails[i] = email.Success && email.Index == 0 && email.Length == values[i].Length;
            if (!emails[i] && labels[i] is not ("密码" or "password" or "pass" or "pwd"))
                TryParseOtp(values[i], "", out profiles[i], out codes[i], out _);
        }
        // Explicit keys win. Otherwise prefer the customary third/later column,
        // while still accepting a key at either end or immediately after an email.
        int otpIndex = -1;
        int bestScore = -1;
        for (int i = 0; i < fields.Length; i++)
        {
            if (profiles[i] is null && codes[i] is null) continue;
            int score = (profiles[i] is not null ? 100 : 0)
                + (labels[i] is "2fa" or "totp" or "secret" or "密钥" ? 1000 : 0)
                + (values[i].StartsWith("otpauth:", StringComparison.OrdinalIgnoreCase) ? 1000 : 0)
                + (i >= 2 ? 5 : 0);
            if (score > bestScore) { bestScore = score; otpIndex = i; }
        }
        int accountIndex = Array.FindIndex(labels, x => x is "账号" or "account" or "用户名" or "username");
        if (accountIndex < 0 && fields[0].Length > 0 && otpIndex != 0 &&
            labels[0] is not ("密码" or "password" or "pass" or "pwd"))
            accountIndex = 0;
        if (accountIndex < 0) accountIndex = Array.FindIndex(emails, x => x);
        int passwordIndex = Array.FindIndex(labels, x => x is "密码" or "password" or "pass" or "pwd");
        if (passwordIndex < 0 && accountIndex >= 0)
        {
            int next = accountIndex + 1;
            while (next < fields.Length && emails[next]) next++;
            if (next < fields.Length && next != otpIndex) passwordIndex = next;
        }

        string name = accountIndex >= 0 ? values[accountIndex] : "";
        string password = passwordIndex >= 0 ? values[passwordIndex] : "";
        // Account credentials still support field extraction/password generation,
        // but numbers and unrelated dashed prose are never accepted as OTPs.
        if (otpIndex < 0 && !Delimiter().IsMatch(source) &&
            !(emails.Any(x => x) && password.Length > 0)) return false;
        TotpProfile? otp = otpIndex >= 0 ? profiles[otpIndex] : null;
        string? code = otpIndex >= 0 ? codes[otpIndex] : null;
        if (otp is not null && otp.Label.Length == 0) otp = otp with { Label = name };
        var display = new List<ParsedField>();
        int emailCount = 0, contentCount = 0;
        for (int i = 0; i < fields.Length; i++)
        {
            if (values[i].Length == 0) continue;
            string label = i == otpIndex ? otp is null ? "验证码" : "2FA 密钥"
                : emails[i] ? ++emailCount == 1 ? "邮箱" : $"邮箱 {emailCount}"
                : i == passwordIndex ? "密码"
                : i == accountIndex ? "账号"
                : $"内容 {++contentCount}";
            display.Add(new ParsedField(label, i == otpIndex ? otp?.Secret ?? code! : values[i]));
            if (i == otpIndex && values[i].StartsWith("otpauth:", StringComparison.OrdinalIgnoreCase))
                display.Add(new ParsedField("2FA 链接", values[i]));
        }
        var extras = values.Where((_, i) => i != accountIndex && i != passwordIndex && i != otpIndex).ToArray();
        account = new ParsedAccount(name, password, otp, extras, code, source,
            otpIndex < 0 ? "未识别到有效 2FA，其他字段仍可复制。" : null) { Fields = display.AsReadOnly() };
        return true;
    }

    private static string[] Tokenize(string source)
    {
        var fields = new List<string>();
        var emails = new List<(int Index, int Length)>();
        foreach (Match match in Email().Matches(source))
        {
            int localEnd = match.Value.IndexOf('@');
            int protectedStart = 0, partStart = 0;
            for (int i = 0; i < localEnd; i++)
            {
                if (match.Value[i] != '-') continue;
                if (TryParseOtp(match.Value[partStart..i], "", out var prefixKey, out _, out _) && prefixKey is not null)
                    protectedStart = i + 1;
                partStart = i + 1;
            }
            emails.Add((match.Index + protectedStart, match.Length - protectedStart));
        }
        int emailIndex = 0, start = 0, cursor = 0;
        while (cursor < source.Length)
        {
            while (emailIndex < emails.Count && emails[emailIndex].Index < cursor) emailIndex++;
            if (emailIndex < emails.Count && emails[emailIndex].Index == cursor)
            {
                cursor += emails[emailIndex].Length;
                continue;
            }
            if (source.AsSpan(cursor).StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
            {
                int end = source.IndexOfAny([' ', '\t'], cursor);
                if (end < 0) end = source.Length;
                // A URI's own label/algorithm hyphens are not field delimiters.
                if (TryParseOtp(source[cursor..end], "", out _, out _, out _)) { cursor = end; continue; }
                int split = source.IndexOf('-', cursor);
                int attempts = 0;
                while (split >= 0 && split < end && attempts++ < 128)
                {
                    if (TryParseOtp(source[cursor..split], "", out var uriProfile, out _, out _) && uriProfile is not null)
                    { cursor = split; break; }
                    split = source.IndexOf('-', split + 1);
                }
            }
            if (source[cursor] is '-' or '\t')
            {
                fields.Add(source[start..cursor].Trim());
                if (source[cursor] == '-') while (cursor < source.Length && source[cursor] == '-') cursor++;
                else cursor++;
                start = cursor;
            }
            else cursor++;
        }
        fields.Add(source[start..].Trim());
        return fields.ToArray();
    }

    private static bool TryParseOtp(string value, string account, out TotpProfile? profile, out string? staticCode, out string? error)
    {
        profile = null;
        staticCode = null;
        error = null;
        if (value.StartsWith("otpauth:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                profile = ParseUri(value, account);
                return true;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
            {
                error = ex.Message;
                return false;
            }
        }

        // Do not interpret digits embedded in URLs or arbitrary prose as a secret/code.
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            string normalized = Base32Codec.Normalize(SecretLabel().Replace(value, ""));
            if (normalized.TrimEnd('=').Length >= 16 && normalized.Length <= 8192 && normalized.Any(char.IsAsciiLetter) &&
                normalized.All(c => c is >= 'A' and <= 'Z' or >= '2' and <= '7' or '='))
            {
                try
                {
                    byte[] decoded = Base32Codec.Decode(normalized);
                    CryptographicOperations.ZeroMemory(decoded);
                    profile = new TotpProfile(normalized.TrimEnd('='), account);
                    return true;
                }
                catch (FormatException ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
        }
        error = "仅识别 Base32 2FA 密钥或 otpauth://totp 链接，普通数字不会作为验证码。";
        return false;
    }

    private static TotpProfile ParseUri(string value, string account)
    {
        _ = DecodeUriPart(value, false);
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ||
            !uri.Scheme.Equals("otpauth", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("otpauth 链接格式无效。");
        if (!uri.Host.Equals("totp", StringComparison.OrdinalIgnoreCase))
            throw new FormatException(uri.Host.Equals("hotp", StringComparison.OrdinalIgnoreCase)
                ? "暂不支持 HOTP 计数型验证码，请使用 TOTP 密钥。"
                : "仅支持 otpauth://totp 链接。");
        if (uri.Fragment.Length > 0 || uri.UserInfo.Length > 0 || !uri.IsDefaultPort)
            throw new FormatException("otpauth 链接包含无效片段、用户信息或端口。");

        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = part.IndexOf('=');
            string name = DecodeUriPart(equals < 0 ? part : part[..equals], true);
            string content = DecodeUriPart(equals < 0 ? "" : part[(equals + 1)..], true);
            if (!query.TryAdd(name, content))
                throw new FormatException("otpauth 链接包含重复参数。");
        }
        if (!query.TryGetValue("secret", out string? secret) || string.IsNullOrWhiteSpace(secret))
            throw new FormatException("otpauth 链接缺少 secret 密钥。");
        byte[] decoded = Base32Codec.Decode(secret);
        CryptographicOperations.ZeroMemory(decoded);

        int digits = ReadNumber(query, "digits", 6);
        int period = ReadNumber(query, "period", 30);
        string algorithm = Totp.CanonicalAlgorithm(query.GetValueOrDefault("algorithm", "SHA1"));
        string label = DecodeUriPart(uri.AbsolutePath.TrimStart('/'), false);
        string issuer = query.GetValueOrDefault("issuer", "");
        int colon = label.IndexOf(':');
        if (colon >= 0)
        {
            if (issuer.Length == 0) issuer = label[..colon];
            label = label[(colon + 1)..];
        }
        if (label.Length == 0) label = account;
        var profile = new TotpProfile(Base32Codec.Normalize(secret).TrimEnd('='), label, issuer, digits, period, algorithm);
        Totp.Validate(profile);
        return profile;
    }

    private static int ReadNumber(Dictionary<string, string> query, string key, int defaultValue)
    {
        if (!query.TryGetValue(key, out string? value)) return defaultValue;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int result))
            throw new FormatException($"otpauth 的 {key} 参数无效。");
        return result;
    }

    private static string DecodeUriPart(string value, bool plusAsSpace)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] != '%') continue;
            if (i + 2 >= value.Length || !Uri.IsHexDigit(value[i + 1]) || !Uri.IsHexDigit(value[i + 2]))
                throw new FormatException("otpauth 链接中的百分号编码无效。");
            i += 2;
        }
        return Uri.UnescapeDataString(plusAsSpace ? value.Replace('+', ' ') : value);
    }

    private static ParseResult Failure(string error) => new(Array.Empty<ParsedAccount>(), error, false);
}
