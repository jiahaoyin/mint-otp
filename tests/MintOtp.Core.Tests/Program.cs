using System.Text;
using MintOtp.Core;

int passed = 0;
var failures = new List<string>();
void Test(string name, Action body)
{
    try { body(); passed++; }
    catch (Exception ex) { failures.Add($"{name}: {ex.GetType().Name}: {ex.Message}"); }
}
void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}; got {actual}.");
}
void True(bool condition)
{
    if (!condition) throw new InvalidOperationException("Expected true.");
}
void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
string EncodeBase32(string text)
{
    const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    var output = new StringBuilder();
    int buffer = 0, bits = 0;
    foreach (byte item in Encoding.ASCII.GetBytes(text))
    {
        buffer = (buffer << 8) | item;
        bits += 8;
        while (bits >= 5)
        {
            bits -= 5;
            output.Append(alphabet[(buffer >> bits) & 31]);
        }
        buffer &= (1 << bits) - 1;
    }
    if (bits > 0) output.Append(alphabet[(buffer << (5 - bits)) & 31]);
    return output.ToString();
}

// RFC 6238 Appendix B: all six timestamps for each of the three HMAC algorithms.
long[] times = [59, 1111111109, 1111111111, 1234567890, 2000000000, 20000000000];
string[][] vectors =
[
    ["94287082", "07081804", "14050471", "89005924", "69279037", "65353130"],
    ["46119246", "68084774", "67062674", "91819424", "90698825", "77737706"],
    ["90693936", "25091201", "99943326", "93441116", "38618901", "47863826"]
];
string[] algorithms = ["SHA1", "SHA256", "SHA512"];
string[] keys =
[
    "12345678901234567890",
    "12345678901234567890123456789012",
    "1234567890123456789012345678901234567890123456789012345678901234"
];
for (int algorithmIndex = 0; algorithmIndex < algorithms.Length; algorithmIndex++)
{
    int a = algorithmIndex;
    for (int timeIndex = 0; timeIndex < times.Length; timeIndex++)
    {
        int t = timeIndex;
        Test($"RFC6238 {algorithms[a]} {times[t]}", () =>
            Equal(vectors[a][t], Totp.Generate(new(EncodeBase32(keys[a]), Digits: 8, Algorithm: algorithms[a]), DateTimeOffset.FromUnixTimeSeconds(times[t]))));
    }
}

const string secret = "JBSWY3DPEHPK3PXP";
Test("6 digit truncation", () => Equal("287082", Totp.Generate(new(EncodeBase32(keys[0])), DateTimeOffset.FromUnixTimeSeconds(59))));
Test("Boundary starts full period", () => Equal(30, Totp.SecondsRemaining(new(secret), DateTimeOffset.FromUnixTimeSeconds(60))));
Test("Boundary last second", () => Equal(1, Totp.SecondsRemaining(new(secret), DateTimeOffset.FromUnixTimeSeconds(59))));
Test("Same counter same code", () => Equal(Totp.Generate(new(secret), DateTimeOffset.FromUnixTimeSeconds(30)), Totp.Generate(new(secret), DateTimeOffset.FromUnixTimeSeconds(59))));
Test("Nondefault period", () => Equal(45, Totp.SecondsRemaining(new(secret, Period: 45), DateTimeOffset.FromUnixTimeSeconds(90))));
Test("Timezone offset stable", () => Equal(Totp.Generate(new(secret), DateTimeOffset.UnixEpoch.AddSeconds(59)), Totp.Generate(new(secret), DateTimeOffset.UnixEpoch.AddSeconds(59).ToOffset(TimeSpan.FromHours(8)))));
Test("Bad digits rejected", () => Throws<ArgumentException>(() => Totp.Generate(new(secret, Digits: 7), DateTimeOffset.UtcNow)));
Test("Bad period rejected", () => Throws<ArgumentException>(() => Totp.Generate(new(secret, Period: 0), DateTimeOffset.UtcNow)));
Test("Bad algorithm rejected", () => Throws<ArgumentException>(() => Totp.Generate(new(secret, Algorithm: "MD5"), DateTimeOffset.UtcNow)));
Test("Pre-epoch rejected", () => Throws<ArgumentOutOfRangeException>(() => Totp.Generate(new(secret), DateTimeOffset.UnixEpoch.AddSeconds(-1))));
Test("Base32 lowercase whitespace", () => Equal(Convert.ToHexString(Base32Codec.Decode(secret)), Convert.ToHexString(Base32Codec.Decode("jbsw y3dp ehpk 3pxp"))));
Test("Base32 canonical pad", () => Equal("f", Encoding.ASCII.GetString(Base32Codec.Decode("MY======"))));
Test("Base32 no pad", () => Equal("f", Encoding.ASCII.GetString(Base32Codec.Decode("MY"))));
Test("Base32 reject tail", () => Throws<FormatException>(() => Base32Codec.Decode("MZ======")));
Test("Base32 reject short pad", () => Throws<FormatException>(() => Base32Codec.Decode("MY=====")));
Test("Base32 reject middle pad", () => Throws<FormatException>(() => Base32Codec.Decode("MY=====A")));
Test("Base32 reject extra pad", () => Throws<FormatException>(() => Base32Codec.Decode("MZXW6YTB========")));
Test("Base32 reject invalid length", () => Throws<FormatException>(() => Base32Codec.Decode("M")));
Test("Base32 reject illegal chars", () => Throws<FormatException>(() => Base32Codec.Decode("M1======")));
Test("Base32 reject empty", () => Throws<FormatException>(() => Base32Codec.Decode("  ")));

Test("Bare secret", () => Equal(secret, ClipboardParser.Parse(secret).Accounts.Single().Otp!.Secret));
Test("Bare code ignored", () => True(!ClipboardParser.Parse("012345").IsRecognized));
Test("Eight digit code ignored", () => True(!ClipboardParser.Parse("12345678").IsRecognized));
Test("Chinese numeric code text ignored", () => True(!ClipboardParser.Parse("您的验证码：123456，五分钟内有效。").IsRecognized));
Test("English numeric code text ignored", () => True(!ClipboardParser.Parse("Your verification code is 123456.").IsRecognized));
Test("Ambiguous codes rejected", () => True(!ClipboardParser.Parse("验证码:123456 验证码:654321").IsRecognized));
Test("Long number never shortened", () => True(!ClipboardParser.Parse("验证码:123456789").IsRecognized));
Test("Phone number ignored", () => True(!ClipboardParser.Parse("13812345678").IsRecognized));
Test("Non-ASCII digits ignored", () => True(!ClipboardParser.Parse("١٢٣٤٥٦").IsRecognized));
Test("English label boundary", () => True(!ClipboardParser.Parse("NOTP=123456").IsRecognized));
Test("Random URL ignored", () => True(!ClipboardParser.Parse("https://example.com/JBSWY3DPEHPK3PXP").IsRecognized));
Test("URL containing labeled code ignored", () => True(!ClipboardParser.Parse("https://example.com/?OTP=123456").IsRecognized));
Test("Short English ignored", () => True(!ClipboardParser.Parse("hello").IsRecognized));
Test("Empty content", () => True(!ClipboardParser.Parse("").IsRecognized));
Test("Every dash run splits and retains all contents", () =>
{
    ParsedAccount row = ClipboardParser.Parse($"user@example.com----pa--ss-word---{secret}---region=US----note").Accounts.Single();
    Equal("user@example.com", row.Account);
    Equal("pa", row.Password);
    Equal(secret, row.Otp!.Secret);
    Equal("ss", row.Extras[0]);
    Equal("word", row.Extras[1]);
    Equal("region=US", row.Extras[2]);
    Equal("note", row.Extras[3]);
    Equal(7, row.Fields.Count);
});
Test("Tab separators preserve empty fields", () =>
{
    ParsedAccount row = ClipboardParser.Parse($"name\t\t{secret}\t\tlast").Accounts.Single();
    Equal("", row.Password);
    Equal("", row.Extras[0]);
    Equal("last", row.Extras[1]);
});
Test("Tab empty 2FA warning", () =>
{
    ParsedAccount row = ClipboardParser.Parse("name\tpassword\t\tother").Accounts.Single();
    True(row.Otp is null && row.Warning is not null);
    Equal("", row.Extras[0]);
    Equal("other", row.Extras[1]);
});
Test("Leading empty account does not block valid 2FA", () => Equal(secret, ClipboardParser.Parse($"\tpassword\t{secret}").Accounts.Single().Otp!.Secret));
Test("Trailing empty extras preserved", () =>
{
    ParsedAccount row = ClipboardParser.Parse($"name\tpassword\t{secret}\t\t").Accounts.Single();
    Equal(2, row.Extras.Count);
    Equal("", row.Extras[1]);
});
Test("Bad secret retains account", () =>
{
    ParsedAccount row = ClipboardParser.Parse("name---password---bad-secret---extra").Accounts.Single();
    True(row.Otp is null && row.Warning is not null);
    Equal("password", row.Password);
});
Test("Account number is retained as content", () => True(ClipboardParser.Parse("user---password---123456").Accounts.Single() is { StaticCode: null, Otp: null }));
Test("Two field account", () => Equal("password", ClipboardParser.Parse("user---password").Accounts.Single().Password));
Test("Single dash account", () =>
{
    var row = ClipboardParser.Parse($"user@example.com-password-{secret}-region=US").Accounts.Single();
    Equal("user@example.com", row.Account); Equal("password", row.Password);
    Equal(secret, row.Otp!.Secret); Equal("region=US", row.Extras[0]);
});
Test("Email internal hyphens protected while fields remain separate", () =>
{
    var row = ClipboardParser.Parse($"first-last@sub-domain.example.com-pa--ss-word-{secret}-extra").Accounts.Single();
    Equal("first-last@sub-domain.example.com", row.Account); Equal("pa", row.Password); Equal(secret, row.Otp!.Secret);
    Equal("ss", row.Extras[0]); Equal("word", row.Extras[1]);
});
Test("Dash row secret beyond third field", () => Equal(secret, ClipboardParser.Parse($"user-password-other-{secret}-extra").Accounts.Single().Otp!.Secret));
Test("Strong separator secret beyond third field", () =>
{
    var row = ClipboardParser.Parse($"user---password---recovery@example.com---{secret}---extra").Accounts.Single();
    Equal(secret, row.Otp!.Secret); Equal("recovery@example.com", row.Extras[0]); Equal("extra", row.Extras[1]);
});
Test("Two field secret supported", () =>
{
    var row = ClipboardParser.Parse($"user---{secret}").Accounts.Single();
    Equal(secret, row.Otp!.Secret); Equal("", row.Password);
});
Test("Single dash only secret", () => Equal(secret, ClipboardParser.Parse($"2FA-{secret}").Accounts.Single().Otp!.Secret));
Test("Base32-looking password is not treated as key", () =>
{
    var row = ClipboardParser.Parse($"user@example.com-ABCDEFGHIJKLMNOP-{secret}-extra").Accounts.Single();
    Equal(secret, row.Otp!.Secret); Equal("ABCDEFGHIJKLMNOP", row.Password);
});
Test("Numeric password is not treated as code", () => True(ClipboardParser.Parse("user@example.com-123456-654321-extra").Accounts.Single() is { StaticCode: null, Otp: null, Password: "123456" }));
Test("Hyphenated email password is not treated as key", () => Equal(secret, ClipboardParser.Parse($"first-last@sub-domain.example.com-ABCDEFGHIJKLMNOP-{secret}").Accounts.Single().Otp!.Secret));
Test("Mixed single and long dash separators", () => Equal(secret, ClipboardParser.Parse($"user@example.com----password-{secret}---extra").Accounts.Single().Otp!.Secret));
Test("Account and secret without password", () => Equal(secret, ClipboardParser.Parse($"user@example.com-{secret}-extra").Accounts.Single().Otp!.Secret));
Test("Long dash text does not allocate quadratic suffixes", () =>
{
    string value = "user-password-" + string.Join('-', Enumerable.Repeat("word", 10000));
    long before = GC.GetAllocatedBytesForCurrentThread();
    True(!ClipboardParser.Parse(value).IsRecognized);
    True(GC.GetAllocatedBytesForCurrentThread() - before < 30_000_000);
});
Test("Double dash separator", () => Equal(secret, ClipboardParser.Parse($"user--password--{secret}--extra").Accounts.Single().Otp!.Secret));
Test("Single dash numbers are ordinary fields", () => True(ClipboardParser.Parse("user@example.com-password-012345-extra").Accounts.Single() is { StaticCode: null, Otp: null }));
Test("Hyphens with spaces", () => Equal(secret, ClipboardParser.Parse($"user@example.com - password - {secret} - extra").Accounts.Single().Otp!.Secret));
Test("Secret priority over numeric parameter", () => Equal(secret, ClipboardParser.Parse($"user---password---123456---{secret}").Accounts.Single().Otp!.Secret));
Test("Dash URI retains algorithm hyphen", () => Equal("SHA256", ClipboardParser.Parse($"user-password-otpauth://totp/user-label?secret={secret}&algorithm=SHA-256").Accounts.Single().Otp!.Algorithm));
Test("Secret label", () => Equal(secret, ClipboardParser.Parse($"2FA: {secret}").Accounts.Single().Otp!.Secret));
Test("Dash in unrelated URL ignored", () => True(!ClipboardParser.Parse($"https://example.com/user-{secret}").IsRecognized));
Test("Key at beginning with email and password", () =>
{
    var row = ClipboardParser.Parse($"{secret}-hello@example.com-Pass!2026-extra").Accounts.Single();
    Equal(secret, row.Otp!.Secret); Equal("hello@example.com", row.Account); Equal("Pass!2026", row.Password);
    Equal(4, row.Fields.Count);
});
Test("Key at beginning with hyphenated email", () =>
{
    var row = ClipboardParser.Parse($"{secret}-first-last@sub-domain.example.com-Pass!2026").Accounts.Single();
    Equal(secret, row.Otp!.Secret); Equal("first-last@sub-domain.example.com", row.Account);
});
Test("Key directly after email with further contents", () =>
{
    var row = ClipboardParser.Parse($"hello@example.com-{secret}-备注A-备注B").Accounts.Single();
    Equal(secret, row.Otp!.Secret); Equal("", row.Password);
    Equal("备注A", row.Fields[2].Value); Equal("备注B", row.Fields[3].Value);
});
Test("Different separators keep independent fields", () =>
{
    var row = ClipboardParser.Parse($"hello@example.com-A!b--字符A---{secret}----backup@example.com-----字符B").Accounts.Single();
    Equal(secret, row.Otp!.Secret);
    Equal("hello@example.com|A!b|字符A|JBSWY3DPEHPK3PXP|backup@example.com|字符B", string.Join('|', row.Fields.Select(x => x.Value)));
    Equal("邮箱", row.Fields[0].Label); Equal("密码", row.Fields[1].Label); Equal("邮箱 2", row.Fields[4].Label);
});
Test("Any dash count", () =>
{
    for (int count = 1; count <= 16; count++)
    {
        string dash = new('-', count);
        var row = ClipboardParser.Parse($"hello@example.com{dash}Pass!{dash}{secret}{dash}extra").Accounts.Single();
        Equal(secret, row.Otp!.Secret); Equal(4, row.Fields.Count);
    }
});
Test("Explicit password before email", () =>
{
    var row = ClipboardParser.Parse($"密码:Abc!2026---{secret}-邮箱:hello@example.com--额外内容").Accounts.Single();
    Equal("Abc!2026", row.Password); Equal("hello@example.com", row.Account);
    Equal("密码", row.Fields[0].Label); Equal("2FA 密钥", row.Fields[1].Label);
});
Test("No account required", () =>
{
    var row = ClipboardParser.Parse($"---{secret}--other").Accounts.Single();
    Equal(secret, row.Otp!.Secret); Equal(2, row.Fields.Count);
});
Test("Standalone secret has a full visible value", () =>
{
    var row = ClipboardParser.Parse(secret).Accounts.Single();
    Equal(1, row.Fields.Count); Equal(secret, row.Fields[0].Value);
});
Test("Provisioning URI has full secret and source link", () =>
{
    var row = ClipboardParser.Parse($"otpauth://totp/user?secret={secret}").Accounts.Single();
    True(row.Fields.Any(x => x.Label == "2FA 密钥" && x.Value == secret));
    True(row.Fields.Any(x => x.Label == "2FA 链接" && x.Value.StartsWith("otpauth://")));
});
Test("Embedded URI followed by dash contents", () =>
{
    var row = ClipboardParser.Parse($"hello@example.com-Pass!-otpauth://totp/user?secret={secret}---备用").Accounts.Single();
    Equal(secret, row.Otp!.Secret); True(row.Fields.Any(x => x.Value == "备用"));
});
Test("Long plaintext is not shortened", () =>
{
    string longContent = new('中', 300);
    var row = ClipboardParser.Parse($"hello@example.com-Pass!-{secret}-{longContent}").Accounts.Single();
    Equal(longContent, row.Fields[^1].Value);
});
Test("Tab contents are not merged into a secret", () =>
{
    var row = ClipboardParser.Parse($"name\t{secret}\tlast").Accounts.Single();
    Equal(secret, row.Otp!.Secret); True(row.Fields.Any(x => x.Value == "last"));
});
Test("Labeled code in record does not discard other fields", () =>
{
    var row = ClipboardParser.Parse("hello@example.com-password-验证码:123456-extra").Accounts.Single();
    True(row.StaticCode is null && row.Otp is null); Equal(4, row.Fields.Count);
});
Test("Real key wins over labeled static code", () =>
{
    var row = ClipboardParser.Parse($"{secret}-验证码:123456").Accounts.Single();
    Equal(secret, row.Otp!.Secret); Equal(2, row.Fields.Count);
});
Test("Secret extraction from every field position", () =>
{
    for (int position = 0; position < 5; position++)
    {
        var fields = new[] { "内容A", "内容B", "内容C", "内容D" }.ToList();
        fields.Insert(position, secret);
        string source = fields[0];
        for (int i = 1; i < fields.Count; i++) source += new string('-', i) + fields[i];
        var row = ClipboardParser.Parse(source).Accounts.Single();
        Equal(secret, row.Otp!.Secret); True(fields.SequenceEqual(row.Fields.Select(f => f.Value)));
    }
});
Test("URI at beginning with email and password", () =>
{
    var row = ClipboardParser.Parse($"otpauth://totp/user?secret={secret}-hello@example.com-Pass!2026").Accounts.Single();
    Equal(secret, row.Otp!.Secret); Equal("hello@example.com", row.Account); Equal("Pass!2026", row.Password);
});
Test("Mixed valid invalid batch", () => Equal(1, ClipboardParser.Parse($"noise 12345\nfirst---pw---{secret}\nunknown text\n123456").Accounts.Count));
Test("Blank lines ignored", () => Equal(1, ClipboardParser.Parse($"\n\r\n{secret}\n").Accounts.Count));
Test("128KiB input limit", () => True(ClipboardParser.Parse(new string('X', 131073)).Error!.Contains("128")));
Test("128KiB measured in UTF8", () => True(ClipboardParser.Parse(new string('中', 44000)).Error!.Contains("128")));
Test("1000 line limit", () => True(ClipboardParser.Parse(string.Join('\n', Enumerable.Repeat("123456", 1001))).Error!.Contains("1000")));

Test("OTP URI default", () =>
{
    TotpProfile profile = ClipboardParser.Parse($"otpauth://totp/Acme:user%40example.com?secret={secret}&issuer=Acme").Accounts.Single().Otp!;
    Equal(secret, profile.Secret);
    Equal("user@example.com", profile.Label);
    Equal("Acme", profile.Issuer);
    Equal(6, profile.Digits);
    Equal(30, profile.Period);
});
Test("OTP URI custom parameters", () =>
{
    TotpProfile profile = ClipboardParser.Parse($"otpauth://totp/test?secret={secret.ToLowerInvariant()}&digits=8&period=45&algorithm=SHA256").Accounts.Single().Otp!;
    Equal("SHA256", profile.Algorithm);
    Equal(8, profile.Digits);
    Equal(45, profile.Period);
    Equal(secret, profile.Secret);
});
Test("OTP URI in account row", () => Equal("user", ClipboardParser.Parse($"user---password---otpauth://totp/user?secret={secret}").Accounts.Single().Otp!.Label));
Test("Standalone URI repeated hyphens preserved", () => Equal("user----label", ClipboardParser.Parse($"otpauth://totp/Acme:user----label?secret={secret}&issuer=Acme---Suite").Accounts.Single().Otp!.Label));
Test("HOTP rejection explained", () => True(ClipboardParser.Parse($"otpauth://hotp/user?secret={secret}&counter=0").Error!.Contains("HOTP")));
Test("URI missing secret", () => True(!ClipboardParser.Parse("otpauth://totp/user?issuer=Acme").IsRecognized));
Test("URI invalid digits", () => True(!ClipboardParser.Parse($"otpauth://totp/user?secret={secret}&digits=7").IsRecognized));
Test("URI invalid period", () => True(!ClipboardParser.Parse($"otpauth://totp/user?secret={secret}&period=999999999999999999").IsRecognized));
Test("URI unsupported algorithm", () => True(!ClipboardParser.Parse($"otpauth://totp/user?secret={secret}&algorithm=MD5").IsRecognized));
Test("URI duplicate secrets", () => True(!ClipboardParser.Parse($"otpauth://totp/user?secret={secret}&secret={secret}").IsRecognized));
Test("URI illegal secret", () => True(!ClipboardParser.Parse("otpauth://totp/user?secret=INVALID!1").IsRecognized));
Test("URI fragment rejected", () => True(!ClipboardParser.Parse($"otpauth://totp/user?secret={secret}#x").IsRecognized));
Test("URI algorithm alias", () => Equal("SHA512", ClipboardParser.Parse($"otpauth://totp/user?secret={secret}&algorithm=sha-512").Accounts.Single().Otp!.Algorithm));
Test("URI percent encoded secret spacing", () => Equal(secret, ClipboardParser.Parse("otpauth://totp/test?secret=JBSW%20Y3DP%20EHPK%203PXP").Accounts.Single().Otp!.Secret));
Test("URI malformed percent encoding", () => True(!ClipboardParser.Parse($"otpauth://totp/user?secret={secret}&issuer=bad%XZ").IsRecognized));
Test("Malformed inputs never throw", () =>
{
    var random = new Random(6238);
    const string alphabet = "abcXYZ012389!@%&=?\t\r\n-:./[]中\0";
    for (int sample = 0; sample < 1000; sample++)
    {
        string candidate = new(Enumerable.Range(0, random.Next(1, 200)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
        _ = ClipboardParser.Parse(sample % 2 == 0 ? "otpauth://totp/" + candidate : candidate);
    }
});
Test("All numeric shapes never become OTPs", () =>
{
    foreach (string value in new[] { "222222", "234567", "2222222222222222", "2345672345672345", "2FA:123456", "OTP=12345678", "验证码-123456", "111111" })
        True(ClipboardParser.Parse(value).Accounts.All(a => a.Otp is null && a.StaticCode is null));
});
Test("Email password pair recognized without 2FA", () =>
{
    var row = ClipboardParser.Parse("hello@example.com-Pass!2026").Accounts.Single();
    True(row.Otp is null && row.Password == "Pass!2026");
    True(RandomPasswordGenerator.OnRecognition(row).GeneratedPassword is null);
});
Test("Password generator categories and alphabet", () =>
{
    var generated = new HashSet<string>();
    var lengths = new HashSet<int>();
    for (int i = 0; i < 1000; i++)
    {
        string value = RandomPasswordGenerator.Generate();
        True(value.Length is >= 9 and <= 16);
        lengths.Add(value.Length);
        True(value.All(RandomPasswordGenerator.Alphabet.Contains));
        True(value.Any(RandomPasswordGenerator.Digits.Contains) &&
             value.Any(RandomPasswordGenerator.Uppercase.Contains) &&
             value.Any(RandomPasswordGenerator.Lowercase.Contains) &&
             value.Any(RandomPasswordGenerator.Symbols.Contains));
        True(!value.Any("0Oo1IiLl2Zz5Ss8B6G9qg".Contains));
        True(generated.Add(value));
    }
    Equal(8, lengths.Count);
});
Test("Password policy preserves original credentials", () =>
{
    var row = ClipboardParser.Parse($"hello@example.com-Pass!2026-{secret}").Accounts.Single();
    var generated = RandomPasswordGenerator.OnRecognition(row);
    Equal("Pass!2026", generated.Password); True(generated.Fields.SequenceEqual(row.Fields));
    True(generated.GeneratedPassword is { Length: >= 9 and <= 16 });
});
Test("Bare 2FA refreshes its password on each recognition", () =>
{
    var row = ClipboardParser.Parse(secret).Accounts.Single();
    var first = RandomPasswordGenerator.OnRecognition(row);
    var second = RandomPasswordGenerator.OnRecognition(first);
    True(first.GeneratedPassword is { Length: >= 9 and <= 16 });
    True(second.GeneratedPassword is { Length: >= 9 and <= 16 });
    True(first.GeneratedPassword != second.GeneratedPassword);
});
Test("No password generated for arbitrary account text", () =>
{
    var row = ClipboardParser.Parse("user---password---invalid").Accounts.Single();
    True(RandomPasswordGenerator.OnRecognition(row).GeneratedPassword is null);
});
Test("Numeric credential without 2FA does not generate a password", () =>
{
    var row = ClipboardParser.Parse("hello@example.com-123456").Accounts.Single();
    True(row.Otp is null && row.StaticCode is null);
    True(RandomPasswordGenerator.OnRecognition(row).GeneratedPassword is null);
});

DiagnosticLogChecks.Run(Test);
UpdateChecks.Run(Test);
HistoryVaultChecks.Run(Test);
Console.WriteLine($"Core and diagnostic verification: {passed} passed, {failures.Count} failed.");
foreach (string failure in failures) Console.Error.WriteLine(failure);
return failures.Count == 0 ? 0 : 1;
