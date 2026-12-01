namespace MintOtp.Core;

public sealed record TotpProfile(
    string Secret,
    string Label = "",
    string Issuer = "",
    int Digits = 6,
    int Period = 30,
    string Algorithm = "SHA1");

public sealed record ParsedAccount(
    string Account,
    string Password,
    TotpProfile? Otp,
    IReadOnlyList<string> Extras,
    string? StaticCode,
    string SourceText,
    string? Warning = null)
{
    public IReadOnlyList<ParsedField> Fields { get; init; } = Array.Empty<ParsedField>();
    public string? GeneratedPassword { get; init; }
    public bool HasEmailAndPassword => Password.Length > 0 && Fields.Any(field =>
        field.Label == "邮箱" || field.Label.StartsWith("邮箱 ", StringComparison.Ordinal) ||
        field.Label == "账号 / 邮箱" && field.Value.Contains('@'));
}

public sealed record ParsedField(string Label, string Value);

public sealed record ParseResult(
    IReadOnlyList<ParsedAccount> Accounts,
    string? Error,
    bool IsRecognized);
