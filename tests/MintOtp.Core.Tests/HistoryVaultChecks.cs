using System.Security.Cryptography;
using System.Text;
using MintOtp.Core;

internal static class HistoryVaultChecks
{
    private const string Password = "Vault test passphrase 2026";
    private const string Updated = "Vault revised passphrase 2026";
    private const string Raw = "vault@example.com----DemoPassword!----JBSWY3DPEHPK3PXP----备注-东京";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Tickets : IUnlockTicketStore
    {
        public byte[]? Data;
        public byte[]? Load() => Data?.ToArray();
        public void Save(byte[] ticket) => Data = ticket.ToArray();
        public void Clear() => Data = null;
    }

    public static void Run(Action<string, Action> test)
    {
        test("Reopening and restarting do not extend the fixed 24-hour unlock", () =>
        {
            string directory = NewDirectory();
            var clock = new Clock();
            var store = new Tickets();
            var vault = new HistoryVault(directory, store, clock);
            vault.Setup(Password);
            vault.Capture(ClipboardParser.Parse(Raw).Accounts, "test");
            try { vault.UnlockForDay(Updated).Dispose(); throw new InvalidOperationException(); }
            catch (CryptographicException) { }
            Require(store.Data is null);
            vault.UnlockForDay(Password).Dispose();
            clock.Now = clock.Now.AddHours(24).AddSeconds(-1);
            using (var view = vault.Resume()) Require(view?.Read().Records.Single().Original == Raw);
            var restarted = new HistoryVault(directory, store, clock);
            using (var view = restarted.Resume()) Require(view?.Read().Records.Single().Original == Raw);
            clock.Now = clock.Now.AddSeconds(1);
            Require(restarted.Resume() is null && store.Data is null && !vault.IsUnlocked);
            restarted.UnlockForDay(Password).Dispose();
            restarted.ForgetUnlock();
            Require(restarted.Resume() is null && new HistoryVault(directory, store, clock).Resume() is null);
            restarted.UnlockForDay(Password).Dispose();
            var stale = store.Load();
            restarted.ChangePassword(Password, Updated);
            Require(!restarted.IsUnlocked && store.Data is null);
            store.Data = stale;
            Require(new HistoryVault(directory, store, clock).Resume() is null);
            using var valid = restarted.Unlock(Updated);
            Require(valid.Read().Records.Single().Original == Raw);
        });

        test("Recent accounts keep the newest 100 distinct rows, not the last batch", () =>
        {
            var recent = new RecentAccounts();
            for (int i = 0; i < 105; i++)
                recent.Add(RecentAccounts.Snapshot(ClipboardParser.Parse($"person{i}@example.com-Pass!").Accounts, "manual"));
            Require(recent.Items.Length == 100 && recent.Items[0].Account == "person104@example.com" &&
                recent.Items[^1].Account == "person5@example.com");
            var again = RecentAccounts.Snapshot(ClipboardParser.Parse("person5@example.com-Pass!").Accounts, "auto");
            recent.Add(again);
            recent.Add(again);
            Require(recent.Items.Length == 100 && recent.Items[0].Account == "person5@example.com" &&
                recent.Items[1].Account == "person104@example.com" && recent.Items.Count(row => row.Account == "person5@example.com") == 1);
            recent.Clear();
            Require(recent.Items.Length == 0);
        });
        test("Repeated input preserves latest snapshot and changed credentials remain independently accessible", () =>
        {
            var recent = new RecentAccounts();
            var batch = ClipboardParser.Parse(Raw + "\nsecond@example.com-Pass!\n" + Raw);
            var snapshots = RecentAccounts.Snapshot(batch.Accounts.Select(RandomPasswordGenerator.OnRecognition), "manual");
            recent.Add(snapshots);
            Require(recent.Items.Length == 2 && recent.Items[0].Original == Raw && recent.Items[1].Account == "second@example.com");
            var updated = Raw.Replace("DemoPassword!", "ChangedPassword!");
            recent.Add(RecentAccounts.Snapshot(ClipboardParser.Parse(updated).Accounts, "auto"));
            var original = recent.Items[1].Restore();
            Require(recent.Items.Length == 3 && original?.Password == "DemoPassword!" &&
                original.GeneratedPassword == snapshots[0].GeneratedPassword && original.Otp?.Secret == "JBSWY3DPEHPK3PXP");
            Require(recent.Items[0].Original == updated);
            recent.Add(RecentAccounts.Snapshot(ClipboardParser.Parse("not----credentials").Accounts, "manual"));
            Require(recent.Items.Length == 3);
        });
        test("Encrypted recent snapshots survive restart, deduplicate, refresh the top row and keep legacy history", () =>
        {
            string directory = NewDirectory();
            var vault = new HistoryVault(directory);
            vault.Setup(Password);
            var batch = ClipboardParser.Parse(string.Join("\n", Enumerable.Range(0, 103).Select(i => $"person{i}@example.com-Pass!")));
            vault.Capture(batch.Accounts, "manual");
            var accounts = ClipboardParser.Parse(Raw).Accounts.Select(RandomPasswordGenerator.OnRecognition).ToArray();
            vault.Capture(accounts, "first");
            vault.Capture(accounts, "second");
            Require(Directory.GetFiles(Path.Combine(directory, "entries"), "*.entry").Length == 104);
            using var session = new HistoryVault(directory).Unlock(Password);
            var read = session.Read();
            var recent = RecentAccounts.Latest(read.Records);
            Require(recent.Length == 100 && recent[0].Original == Raw && recent[0].Source == "second" &&
                recent[0].GeneratedPassword == accounts[0].GeneratedPassword && recent[1].Account == "person0@example.com");
            vault.Capture(ClipboardParser.Parse("further@example.com-Other!").Accounts, "more");
            vault.Capture(accounts, "again");
            recent = RecentAccounts.Latest(session.Read().Records);
            Require(recent[0].Source == "again" && recent[1].Account == "further@example.com" && recent.Count(r => r.Original == Raw) == 1);
            var restarted = new HistoryVault(directory);
            restarted.Capture(accounts, "after restart");
            recent = RecentAccounts.Latest(session.Read().Records);
            Require(recent[0].Source == "after restart" && recent.Length == 100 && recent.Count(r => r.Original == Raw) == 1);
        });

        test("Local recovery survives password changes, rejects mismatches and preserves encrypted entries", () =>
        {
            string directory = NewDirectory();
            var vault = new HistoryVault(directory);
            Require(!HistoryVault.IsValidPassword("12345") && HistoryVault.IsValidPassword("654321"));
            vault.Setup(Password);
            Require(!vault.HasRecovery);
            vault.Capture(ClipboardParser.Parse(Raw).Accounts, "auto");
            string path = Directory.GetFiles(Path.Combine(directory, "entries"), "*.entry").Single();
            byte[] original = File.ReadAllBytes(path);
            string code = HistoryVault.CreateRecoveryCode();
            string email = "recovery@example.com";
            vault.ChangePassword(Password, "654321", email, code);
            Require(vault.HasRecovery);
            vault.ChangePassword("654321", Updated);
            foreach (var pair in new[] { ("wrong@example.com", code), (email, HistoryVault.CreateRecoveryCode()) })
            {
                try { vault.ResetPassword(pair.Item1, pair.Item2, "333333"); throw new InvalidOperationException(); }
                catch (CryptographicException) { }
            }
            using (var valid = vault.Unlock(Updated)) Require(valid.Read().Records.Single().Original == Raw);
            var reopened = new HistoryVault(directory);
            reopened.ResetPassword("  RECOVERY@example.com ", code.ToLowerInvariant(), "333333");
            RejectPassword(reopened, Updated);
            using var session = reopened.Unlock("333333");
            Require(session.Read().Records.Single().Original == Raw && File.ReadAllBytes(path).SequenceEqual(original));
            string header = File.ReadAllText(Path.Combine(directory, "vault.json"));
            Require(!header.Contains(email) && !header.Contains(code));
            reopened.ChangePassword("333333", Password, email, HistoryVault.CreateRecoveryCode());
            try { reopened.ResetPassword(email, code, Updated); throw new InvalidOperationException(); }
            catch (CryptographicException) { }
        });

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
            vault.Capture(ClipboardParser.Parse(Raw + "\nother@example.com-Other!").Accounts, "手动解析");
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
