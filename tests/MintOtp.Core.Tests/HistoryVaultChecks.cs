using System.Security.Cryptography;
using System.Text;
using MintOtp.Core;

internal static class HistoryVaultChecks
{
    private const string Password = "Vault test passphrase 2026";
    private const string Updated = "Vault revised passphrase 2026";
    private const string Raw = "vault@example.com----DemoPassword!----JBSWY3DPEHPK3PXP----备注-东京";

    public static void Run(Action<string, Action> test)
    {
        test("Vault opt-in, locked capture, correct password, full field search and encrypted storage", () =>
        {
            string directory = NewDirectory();
            var vault = new HistoryVault(directory);
            var accounts = ClipboardParser.Parse(Raw).Accounts;
            Require(!vault.IsConfigured && vault.Capture(accounts, "手动解析") == 0 && !Directory.Exists(directory));
            vault.Setup(Password);
            Require(vault.Capture(ClipboardParser.Parse("unknown----arbitrary").Accounts, "手动解析") == 0);
            Require(vault.Capture(accounts, "手动解析") == 1);
            var reopened = new HistoryVault(directory);
            RejectPassword(reopened, Updated);
            using var session = reopened.Unlock(Password);
            var record = session.Read().Records.Single();
            Require(record.Original == Raw && record.Matches("Vault@example.com") && record.Matches("DemoPassword!") &&
                record.Matches("jbswy3dpehpk3pxp") && record.Matches("东京") && record.Matches(record.Time.ToLocalTime().ToString("yyyy-MM-dd")) &&
                !record.Matches("does-not-exist"));
            Require(record.Fields.Any(field => field.Label == "密码" && field.Value == "DemoPassword!") &&
                record.Fields.Any(field => field.Label == "2FA 密钥" && field.Value == "JBSWY3DPEHPK3PXP"));
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                string disk = Encoding.UTF8.GetString(File.ReadAllBytes(path));
                Require(!disk.Contains(Password) && !disk.Contains("vault@example.com") && !disk.Contains("DemoPassword!") &&
                    !disk.Contains("JBSWY3DPEHPK3PXP"));
            }
        });

        test("Pause persists, password change retains old entries, refresh reads new entries", () =>
        {
            string directory = NewDirectory();
            var vault = new HistoryVault(directory);
            var accounts = ClipboardParser.Parse(Raw).Accounts;
            vault.Setup(Password);
            vault.Capture(accounts, "自动识别");
            vault.SetRecording(false);
            var reopened = new HistoryVault(directory);
            Require(!reopened.IsRecording && reopened.Capture(accounts, "自动识别") == 0);
            reopened.ChangePassword(Password, Updated);
            RejectPassword(reopened, Password);
            using var session = reopened.Unlock(Updated);
            Require(session.Read().Records.Length == 1);
            reopened.SetRecording(true);
            Require(reopened.Capture(accounts, "手动解析") == 1 && session.Read().Records.Length == 2);
        });

        test("A damaged history entry is isolated without dropping valid entries", () =>
        {
            string directory = NewDirectory();
            var vault = new HistoryVault(directory);
            vault.Setup(Password);
            for (int i = 0; i < 2; i++) vault.Capture(ClipboardParser.Parse(Raw).Accounts, "手动解析");
            string path = Directory.EnumerateFiles(Path.Combine(directory, "entries"), "*.entry").First();
            string body = File.ReadAllText(path);
            int offset = body.IndexOf("\"Data\":\"", StringComparison.Ordinal) + 8;
            Require(offset >= 8);
            File.WriteAllText(path, body[..offset] + (body[offset] == 'A' ? "B" : "A") + body[(offset + 1)..]);
            using var session = vault.Unlock(Password);
            var loaded = session.Read();
            Require(loaded.Records.Length == 1 && loaded.UnreadableCount == 1);
        });
    }

    private static string NewDirectory() => Path.Combine(Environment.CurrentDirectory, "artifacts", "vault-tests", Guid.NewGuid().ToString("N"));

    private static void RejectPassword(HistoryVault vault, string password)
    {
        try { using var unexpected = vault.Unlock(password); }
        catch (CryptographicException) { return; }
        throw new InvalidOperationException("Wrong password unlocked history.");
    }

    private static void Require(bool value)
    {
        if (!value) throw new InvalidOperationException("History vault invariant failed.");
    }
}
