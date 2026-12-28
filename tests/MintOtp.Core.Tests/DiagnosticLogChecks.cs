using System.Text.Json;
using MintOtp.Services;

internal static class DiagnosticLogChecks
{
    public static void Run(Action<string, Action> test)
    {
        string root = Path.Combine(Environment.CurrentDirectory, "artifacts", "log-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string archive = Path.Combine(root, "user-data", "Logs");
        string mirror = Path.Combine(root, "app-v1", "logs");
        string keyPath = Path.Combine(root, "user-data", "fingerprint.key");
        var log = new DiagnosticLog(archive, mirror, "1.4.4", keyPath);

        test("Log writes readable UTF-8 JSON with version, timezone and event order", () =>
        {
            log.Write("clipboard.read_succeeded", new { characters = 32 });
            log.Write("input.displayed", new { fields = 4 });
            string[] lines = File.ReadAllLines(Directory.GetFiles(archive, "*.log").Single());
            Require(lines.Length == 2 && log.CanWrite && log.ArchiveAvailable && log.MirrorAvailable);
            using var record = JsonDocument.Parse(lines[1]);
            Require(record.RootElement.GetProperty("version").GetString() == "1.4.4");
            Require(record.RootElement.GetProperty("sequence").GetInt64() == 2);
            Require(DateTimeOffset.TryParse(record.RootElement.GetProperty("time").GetString(), out _));
        });
        test("App-directory log and persistent archive have identical bytes", () =>
        {
            byte[] stored = File.ReadAllBytes(Directory.GetFiles(archive, "*.log").Single());
            byte[] local = File.ReadAllBytes(Directory.GetFiles(mirror, "*.log").Single());
            Require(stored.SequenceEqual(local));
        });
        test("Log can be read while the program continues appending", () =>
        {
            string path = Directory.GetFiles(archive, "*.log").Single();
            using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            log.Write("reader.open");
            Require(reader.Length == new FileInfo(path).Length && log.ArchiveAvailable);
        });
        test("Exception diagnostics omit sensitive message, Data and inner exception text", () =>
        {
            const string sensitive = "private@example.com----TestPassword!----JBSWY3DPEHPK3PXP";
            var exception = new ArgumentException(sensitive, new InvalidOperationException(sensitive));
            exception.Data["clipboard"] = sensitive;
            log.Write("input.failed", error: exception);
            string contents = File.ReadAllText(Directory.GetFiles(archive, "*.log").Single());
            Require(!contents.Contains(sensitive) && !contents.Contains("TestPassword") && !contents.Contains("JBSWY3DPEHPK3PXP"));
            using var record = JsonDocument.Parse(File.ReadAllLines(Directory.GetFiles(archive, "*.log").Single())[^1]);
            Require(record.RootElement.GetProperty("error").GetProperty("type").GetString() == typeof(ArgumentException).FullName);
        });
        test("Upgrade preserves historical files and stable input fingerprints", () =>
        {
            string oldFile = Directory.GetFiles(archive, "*.log").Single();
            string oldBytes = File.ReadAllText(oldFile);
            string? fingerprint = log.Fingerprint("demo@example.com---Password!---JBSWY3DPEHPK3PXP");
            var upgraded = new DiagnosticLog(archive, Path.Combine(root, "app-v2", "logs"), "2.0.0", keyPath);
            upgraded.Write("app.started");
            Require(File.ReadAllText(oldFile) == oldBytes && Directory.GetFiles(archive, "*.log").Length == 2);
            Require(fingerprint is { Length: 24 } && upgraded.Fingerprint("demo@example.com---Password!---JBSWY3DPEHPK3PXP") == fingerprint);
        });
        test("Different installations use different keyed input fingerprints", () =>
        {
            var separate = new DiagnosticLog(Path.Combine(root, "other", "Logs"), null, "1.4.4", Path.Combine(root, "other", "fingerprint.key"));
            Require(log.Fingerprint("same-input") != separate.Fingerprint("same-input"));
        });
        test("Midnight creates a new file without truncating yesterday", () =>
        {
            var now = new DateTimeOffset(2026, 12, 14, 23, 59, 59, TimeSpan.FromHours(8));
            string folder = Path.Combine(root, "midnight");
            var daily = new DiagnosticLog(folder, null, "1.4.4", keyPath, () => now);
            daily.Write("before-midnight");
            now = now.AddSeconds(2);
            daily.Write("after-midnight");
            string[] files = Directory.GetFiles(folder, "*.log");
            Require(files.Length == 2 && files.Any(path => path.Contains("2026-12-14")) && files.Any(path => path.Contains("2026-12-15")));
            Require(files.All(path => File.ReadAllLines(path).Length == 1));
        });
        test("Unwritable application directory falls back to persistent user archive", () =>
        {
            string blocked = Path.Combine(root, "blocked-mirror");
            File.WriteAllText(blocked, "occupied by a file");
            var fallback = new DiagnosticLog(archive, blocked, "1.4.4", keyPath);
            fallback.Write("fallback");
            Require(fallback.CanWrite && fallback.ArchiveAvailable && !fallback.MirrorAvailable && fallback.DirectoryPath == archive);
        });
        test("Unwritable archive uses the application copy and reports archive failure", () =>
        {
            string blocked = Path.Combine(root, "blocked-archive");
            File.WriteAllText(blocked, "occupied by a file");
            var fallback = new DiagnosticLog(blocked, mirror, "1.4.4", keyPath);
            fallback.Write("fallback");
            Require(fallback.CanWrite && !fallback.ArchiveAvailable && fallback.MirrorAvailable && fallback.DirectoryPath == mirror);
        });
        test("Both destinations unavailable do not crash and expose write failure", () =>
        {
            string blocked = Path.Combine(root, "both-blocked");
            File.WriteAllText(blocked, "occupied");
            var blockedLog = new DiagnosticLog(blocked, blocked, "1.4.4", keyPath);
            blockedLog.Write("failed");
            Require(!blockedLog.CanWrite);
        });
        test("Log recovers from an exclusive file lock and reports missed writes", () =>
        {
            string directory = Path.Combine(root, "locked");
            var recovering = new DiagnosticLog(directory, null, "1.4.4", keyPath);
            recovering.Write("first");
            string path = Directory.GetFiles(directory, "*.log").Single();
            using (var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                recovering.Write("blocked");
                Require(!recovering.CanWrite);
            }
            recovering.Write("recovered");
            using var record = JsonDocument.Parse(File.ReadAllLines(path)[^1]);
            Require(recovering.CanWrite && record.RootElement.GetProperty("previousFailedWrites").GetInt32() == 1);
        });
        test("Concurrent events preserve every record and monotonic sequence numbers", () =>
        {
            string directory = Path.Combine(root, "concurrent");
            var concurrent = new DiagnosticLog(directory, null, "1.4.4", keyPath);
            Parallel.For(0, 80, index => concurrent.Write("parallel", new { index }));
            string[] lines = File.ReadAllLines(Directory.GetFiles(directory, "*.log").Single());
            Require(lines.Length == 80);
            for (int index = 0; index < lines.Length; index++)
            {
                using var entry = JsonDocument.Parse(lines[index]);
                Require(entry.RootElement.GetProperty("sequence").GetInt64() == index + 1);
            }
        });
        test("Concurrent sessions never overwrite one another's logs or fingerprint key", () =>
        {
            string folder = Path.Combine(root, "simultaneous");
            string sharedKey = Path.Combine(folder, "fingerprint.key");
            var fingerprints = new System.Collections.Concurrent.ConcurrentBag<string?>();
            Parallel.For(0, 6, _ =>
            {
                var session = new DiagnosticLog(folder, null, "1.4.4", sharedKey);
                session.Write("session");
                fingerprints.Add(session.Fingerprint("same-record"));
            });
            int files = Directory.GetFiles(folder, "*.log").Length;
            int missing = fingerprints.Count(value => value is null);
            int distinct = fingerprints.Distinct().Count();
            if (files != 6 || distinct != 1 || missing != 0)
                throw new InvalidOperationException($"sessions={files}, distinct={distinct}, missing={missing}, keyBytes={new FileInfo(sharedKey).Length}");
            Require(!Directory.EnumerateFiles(folder, "*.pending").Any());
        });
        test("A newly created fingerprint file may briefly be empty before the first write", () =>
        {
            string pending = Path.Combine(root, "pending-key");
            using var creator = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            var initial = new DiagnosticLog(archive, null, "1.5.1", pending);
            var reader = Task.Run(() => initial.Fingerprint("demo"));
            Thread.Sleep(25);
            creator.Write(new byte[32]);
            creator.Flush(true);
            creator.Dispose();
            Require(reader.GetAwaiter().GetResult() is not null);
        });
        test("Absent fingerprint permissions do not prevent writing the available mirror", () =>
        {
            string blockedKey = Path.Combine(root, "key-directory");
            Directory.CreateDirectory(blockedKey);
            var withoutKey = new DiagnosticLog(archive, mirror, "1.4.4", blockedKey);
            withoutKey.Write("no-fingerprint");
            Require(withoutKey.Fingerprint("secret") is null && withoutKey.CanWrite);
        });
        test("Archive and mirror failures use fallback and recover on the next write", () =>
        {
            string folder = Path.Combine(root, "resume");
            string rescue = Path.Combine(root, "backup");
            var resilient = new DiagnosticLog(folder, Path.Combine(root, "blocked-mirror"), "1.5.1", null, fallbackDirectory: rescue);
            resilient.Write("ready");
            using (new FileStream(Directory.GetFiles(folder, "*.log").Single(), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                resilient.Write("during-lock");
                Require(resilient.CanWrite && resilient.FallbackAvailable && resilient.DirectoryPath == rescue);
            }
            resilient.Write("after-lock");
            Require(resilient.DirectoryPath == folder && !resilient.FallbackAvailable);
            Require(File.ReadAllLines(Directory.GetFiles(rescue, "*.log").Single()).Single().Contains("during-lock"));
            Require(File.ReadAllLines(Directory.GetFiles(folder, "*.log").Single()).Last().Contains("after-lock"));
        });
        test("Serialization and invalid paths cannot break subsequent logging", () =>
        {
            var safe = new DiagnosticLog("invalid\0path", mirror, "1.5.1", "invalid\0key");
            safe.Write("invalid", new { callback = (Action)(() => { }) });
            safe.Write("still-running");
            Require(safe.Fingerprint("input") is null && safe.CanWrite && safe.MirrorAvailable);
        });
        if (!OperatingSystem.IsWindows())
        {
            test("Unix logging preserves existing directory permissions and restricts newly created files", () =>
            {
                if (OperatingSystem.IsWindows()) return;
                var folder = Path.Combine(root, "unix-mode");
                Directory.CreateDirectory(folder);
                var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupExecute;
                File.SetUnixFileMode(folder, mode);
                var key = Path.Combine(folder, "key");
                var local = new DiagnosticLog(folder, null, "1.5.1", key);
                local.Write("private");
                Require(local.Fingerprint("demo") is not null && File.GetUnixFileMode(folder) == mode);
                foreach (var file in Directory.GetFiles(folder))
                    Require(File.GetUnixFileMode(file) == (UnixFileMode.UserRead | UnixFileMode.UserWrite));
            });
        }
        test("Before UI initialization the first record is durable and startup failure survives on fallback", () =>
        {
            string startup = Path.Combine(root, "early");
            Directory.CreateDirectory(startup);
            File.WriteAllText(Path.Combine(startup, "Logs"), "blocked");
            File.WriteAllText(Path.Combine(startup, "log-fingerprint.key"), "bad key");
            const string secret = "sensitive@example.com--TestPassword!--JBSWY3DPEHPK3PXP";
            var failure = new InvalidOperationException(secret, new UnauthorizedAccessException(secret));
            try
            {
                AppLog.Run("ui-test", () =>
                {
                    Require(AppLog.CanWrite && AppLog.DirectoryPath == Path.Combine(startup, "Fallback"));
                    Require(File.ReadAllLines(Directory.GetFiles(AppLog.DirectoryPath, "*.log").Single())[0].Contains("app.starting"));
                    AppLog.StartupStep("window.create");
                    throw failure;
                }, startup);
                Require(false);
            }
            catch (InvalidOperationException error) when (error == failure) { }
            string[] records = File.ReadAllLines(Directory.GetFiles(AppLog.DirectoryPath, "*.log").Single());
            Require(records.All(line => !line.Contains("TestPassword") && !line.Contains("sensitive@") && !line.Contains("JBSWY3DPEHPK3PXP")));
            Require(!records.Any(line => line.Contains("app.started")));
            using var failed = JsonDocument.Parse(records.Single(line => line.Contains("app.startup_failed")));
            var entry = failed.RootElement;
            Require(entry.GetProperty("data").GetProperty("stage").GetString() == "window.create");
            Require(entry.GetProperty("error").GetProperty("cause").GetProperty("type").GetString() == typeof(UnauthorizedAccessException).FullName);
            Require(entry.GetProperty("error").GetProperty("frames").GetArrayLength() > 0);
        });
        test("Exit before ready is a startup failure even without an exception", () =>
        {
            int code = AppLog.Run("ui-test", () => 0, Path.Combine(root, "premature"));
            string logText = File.ReadAllText(Directory.GetFiles(AppLog.DirectoryPath, "*.log").Single());
            Require(code != 0 && logText.Contains("app.startup_failed") && logText.Contains("exit_before_ready"));
        });
        test("No writable location still permits launch and reports failure", () =>
        {
            string blocked = Path.Combine(root, "nowhere");
            File.WriteAllText(blocked, "blocked");
            Require(AppLog.Run("ui-test", () => { AppLog.Ready(); return 0; }, blocked) == 0);
            Require(!AppLog.CanWrite && AppLog.StorageStatus.Contains("不可写"));
        });
        test("Post-start exception is never recorded as startup failure", () =>
        {
            try
            {
                AppLog.Run("ui-test", () => { AppLog.Ready(); throw new IOException(); }, Path.Combine(root, "late"));
            }
            catch (IOException) { }
            string logText = File.ReadAllText(Directory.GetFiles(AppLog.DirectoryPath, "*.log").Single());
            Require(logText.Contains("app.started") && logText.Contains("app.runtime_failed") && !logText.Contains("app.startup_failed"));
        });
        test("A second instance exits normally without a spurious failure", () =>
        {
            int code = AppLog.Run("ui-test", () => { AppLog.Ready(redirected: true); return 0; }, Path.Combine(root, "secondary"));
            string logText = File.ReadAllText(Directory.GetFiles(AppLog.DirectoryPath, "*.log").Single());
            Require(code == 0 && logText.Contains("app.startup_redirected") && !logText.Contains("app.startup_failed"));
        });
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Diagnostic log invariant failed.");
    }
}
