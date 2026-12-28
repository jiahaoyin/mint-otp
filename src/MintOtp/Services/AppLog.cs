using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace MintOtp.Services;

/// <summary>Append-only diagnostics. The archive path is independent of app versions and bundles.</summary>
public sealed class DiagnosticLog
{
    private static readonly object FingerprintInitialization = new();
    private readonly object _gate = new();
    private readonly string? _mirrorDirectory;
    private readonly string? _fallbackDirectory;
    private readonly string _session = Guid.NewGuid().ToString("N");
    private readonly string _version;
    private readonly Lazy<byte[]?> _fingerprintKey;
    private readonly Func<DateTimeOffset> _clock;
    private long _sequence;
    private int _failedWrites;

    public DiagnosticLog(string? archiveDirectory, string? mirrorDirectory, string version, string? fingerprintKeyPath,
        Func<DateTimeOffset>? clock = null, string? fallbackDirectory = null)
    {
        ArchiveDirectory = archiveDirectory ?? "";
        _mirrorDirectory = mirrorDirectory;
        _fallbackDirectory = fallbackDirectory;
        _version = version;
        _clock = clock ?? (() => DateTimeOffset.Now);
        // The first startup record must not depend on loading a key.
        _fingerprintKey = new(() => fingerprintKeyPath is null ? null : LoadFingerprintKey(fingerprintKeyPath));
    }

    public string ArchiveDirectory { get; }
    public bool CanWrite { get; private set; }
    public bool ArchiveAvailable { get; private set; }
    public bool MirrorAvailable { get; private set; }
    public bool FallbackAvailable { get; private set; }
    public string DirectoryPath => FallbackAvailable ? _fallbackDirectory! :
        ArchiveAvailable || !MirrorAvailable ? ArchiveDirectory : _mirrorDirectory!;

    public string? Fingerprint(string text) => _fingerprintKey.Value is not { } key ? null :
        Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)))[..24];

    public void Write(string eventName, object? data = null, Exception? error = null)
    {
        try
        {
            lock (_gate)
            {
                var now = _clock();
                // Exception messages, file paths and Data can contain clipboard text. Store only code locations.
                var cause = error?.GetBaseException();
                string line = JsonSerializer.Serialize(new
                {
                    schema = 1, time = now.ToString("O"), level = error is null && eventName != "app.startup_failed" ? "info" : "error",
                    session = _session, process = Environment.ProcessId, thread = Environment.CurrentManagedThreadId,
                    sequence = ++_sequence, version = _version, @event = eventName, data,
                    error = error is null ? null : new
                    {
                        type = error.GetType().FullName, code = error.HResult, frames = Frames(error),
                        cause = cause is null || cause == error ? null :
                            new { type = cause.GetType().FullName, code = cause.HResult, frames = Frames(cause) }
                    },
                    previousFailedWrites = _failedWrites
                }) + "\n";
                string name = $"mint-{now:yyyy-MM-dd}-{Environment.ProcessId}-{_session}.log";
                ArchiveAvailable = ArchiveDirectory.Length > 0 && TryAppend(ArchiveDirectory, name, line);
                MirrorAvailable = _mirrorDirectory is not null && _mirrorDirectory != ArchiveDirectory &&
                    TryAppend(_mirrorDirectory, name, line);
                FallbackAvailable = !ArchiveAvailable && !MirrorAvailable && _fallbackDirectory is not null &&
                    TryAppend(_fallbackDirectory, name, line);
                CanWrite = ArchiveAvailable || MirrorAvailable || FallbackAvailable;
                _failedWrites = CanWrite ? 0 : _failedWrites + 1;
            }
        }
        catch
        {
            // Diagnostics are strictly best-effort. Logging must never take down the app.
            Interlocked.Increment(ref _failedWrites);
        }
    }

    private static string[] Frames(Exception error)
    {
        try
        {
            return new StackTrace(error, false).GetFrames().Take(32)
                .Select(frame => frame.GetMethod())
                .Select(method => method?.DeclaringType?.FullName + "." + method?.Name).ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    private static bool TryAppend(string directory, string name, string line)
    {
        try
        {
            CreatePrivateDirectory(directory);
            string path = Path.Combine(directory, name);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            byte[] bytes = Encoding.UTF8.GetBytes(line);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (IsStorageError(ex)) { return false; }
    }

    private static byte[]? LoadFingerprintKey(string fingerprintKeyPath)
    {
        // Lazy<T> synchronizes one session. Multiple sessions can share the same user directory.
        lock (FingerprintInitialization) return LoadOrCreateKey(fingerprintKeyPath);
    }

    private static byte[]? LoadOrCreateKey(string fingerprintKeyPath)
    {
        try
        {
            string path = Path.GetFullPath(fingerprintKeyPath);
            CreatePrivateDirectory(Path.GetDirectoryName(path)!);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        // On Unix a concurrent CreateNew is visible before the writer has flushed.
                        if (existing.Length == 0 && attempt < 4) throw new IOException("Fingerprint initialization pending.");
                        if (existing.Length != 32) return null;
                        byte[] stored = new byte[32];
                        existing.ReadExactly(stored);
                        return stored;
                    }
                    byte[] key = RandomNumberGenerator.GetBytes(32);
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                    if (!OperatingSystem.IsWindows())
                        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    // Publish a fully written key atomically. A second process that wins
                    // the race owns the key, so the next attempt must read its file.
                    string pending = path + "." + Guid.NewGuid().ToString("N") + ".pending";
                    try
                    {
                        using (var created = new FileStream(pending, options))
                        {
                            created.Write(key);
                            created.Flush(flushToDisk: true);
                        }
                        File.Move(pending, path, overwrite: false);
                        return key;
                    }
                    finally { if (File.Exists(pending)) File.Delete(pending); }
                }
                catch (IOException) when (attempt < 4) { Thread.Sleep(20); }
            }
        }
        catch (Exception ex) when (IsStorageError(ex)) { }
        return null;
    }

    private static void CreatePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else
        {
            const UnixFileMode userOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            // Only set permissions on creation. Respect a pre-existing read-only directory.
            Directory.CreateDirectory(directory, userOnly);
        }
    }

    private static bool IsStorageError(Exception error) => error is IOException or
        UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException;
}

public static class AppLog
{
    private static DiagnosticLog? _log;
    private static string? _startupStage;
    private static long _startedAt;
    private static int _handlersInstalled;

    public static string ArchiveDirectory => _log?.ArchiveDirectory ?? "";
    public static string DirectoryPath => _log?.DirectoryPath ?? ArchiveDirectory;
    public static bool CanWrite => _log?.CanWrite == true;
    public static bool IsTestMode { get; private set; }
    public static string StorageStatus => _log?.ArchiveAvailable == true
        ? "日志可读写 · 更新后保留"
        : _log?.MirrorAvailable == true ? "日志仅存应用目录，请检查存档目录权限"
        : _log?.FallbackAvailable == true ? (OperatingSystem.IsMacOS()
            ? "正在使用备用日志目录，请检查存档目录权限" : "日志暂存于临时目录，请及时备份")
        : "日志目录不可写，请检查权限或磁盘空间";

    // Keep framework types out of the entry point so their load failures are caught here.
    public static int Run(string frontend, Func<int> start, string? testDirectory = null)
    {
        Initialize(frontend, testDirectory);
        try
        {
            int code = start();
            if (FailStartup("exit_before_ready", null, code)) return code == 0 ? 1 : code;
            return code;
        }
        catch (Exception error)
        {
            if (!FailStartup("exception", error)) Write("app.runtime_failed", error: error);
            throw;
        }
    }

    public static void Initialize(string frontend, string? testDirectory = null)
    {
        _startedAt = Stopwatch.GetTimestamp();
        _startupStage = "entry";
        IsTestMode = testDirectory is not null;
        _log = null;
        try
        {
            bool mac = OperatingSystem.IsMacOS();
            string? data = testDirectory;
            string? archive = null;
            if (testDirectory is null)
            {
                string user = Environment.GetFolderPath(mac
                    ? Environment.SpecialFolder.UserProfile : Environment.SpecialFolder.LocalApplicationData,
                    Environment.SpecialFolderOption.DoNotVerify);
                // An empty special folder must never resolve to the working directory.
                if (Path.IsPathFullyQualified(user))
                {
                    data = mac ? Path.Combine(user, "Library", "Application Support", "MintOtp") : Path.Combine(user, "MintOtp");
                    if (mac) archive = Path.Combine(user, "Library", "Logs", "MintOtp");
                }
            }
            string? dataLogs = data is null ? null : Path.Combine(data, "Logs");
            string? fallback = testDirectory is not null ? Path.Combine(testDirectory, "Fallback") :
                mac && dataLogs is not null ? dataLogs : TemporaryDirectory();
            string? mirror = !IsTestMode && OperatingSystem.IsWindows() ? Path.Combine(AppContext.BaseDirectory, "logs") : null;
            string version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "unknown";
            _log = new DiagnosticLog(archive ?? dataLogs, mirror, version,
                data is null ? null : Path.Combine(data, "log-fingerprint.key"), fallbackDirectory: fallback);
            // Probe with a real, flushed record, not a directory existence or ACL check.
            Write("app.starting", new
            {
                frontend, os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                runtime = Environment.Version.ToString()
            });
            Write("logs.storage_ready", new
            {
                archiveWritable = _log.ArchiveAvailable, mirrorWritable = _log.MirrorAvailable,
                fallbackWritable = _log.FallbackAvailable, fingerprintAvailable = Fingerprint("probe") is not null
            });
            if (Interlocked.Exchange(ref _handlersInstalled, 1) != 0) return;
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                var error = args.ExceptionObject as Exception;
                if (args.IsTerminating) FailStartup("unhandled_exception", error);
                Write("app.unhandled_exception", new { terminating = args.IsTerminating }, error);
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
                Write("app.unobserved_task_exception", error: args.Exception);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                FailStartup("process_exit", null, Environment.ExitCode);
                Write("app.process_exit");
            };
        }
        catch (Exception error)
        {
            _log ??= new DiagnosticLog(null, null, "unknown", null,
                fallbackDirectory: testDirectory is null ? TemporaryDirectory() : Path.Combine(testDirectory, "Fallback"));
            Write("logs.initialization_failed", error: error);
        }
    }

    private static string? TemporaryDirectory()
    {
        try { return Path.Combine(Path.GetTempPath(), "MintOtp", "Logs"); }
        catch { return null; }
    }

    public static void StartupStep(string stage)
    {
        if (_startupStage is null) return;
        _startupStage = stage;
        Write("app.startup_stage", new { stage });
    }

    public static void Ready(bool redirected = false)
    {
        if (Interlocked.Exchange(ref _startupStage, null) is null) return;
        Write(redirected ? "app.startup_redirected" : "app.started",
            new { elapsedMs = (long)Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds });
    }

    private static bool FailStartup(string reason, Exception? error, int? exitCode = null)
    {
        string? stage = Interlocked.Exchange(ref _startupStage, null);
        if (stage is null) return false;
        Write("app.startup_failed", new
        {
            stage, reason, exitCode, elapsedMs = (long)Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds
        }, error);
        return true;
    }

    public static string? Fingerprint(string text)
    {
        try { return _log?.Fingerprint(text); }
        catch { return null; }
    }
    public static void Write(string eventName, object? data = null, Exception? error = null) =>
        _log?.Write(eventName, data, error);

    public static string FieldKind(string label) => label switch
    {
        "验证码" or "验证码（自动）" => "otp",
        "随机密码" => "generated-password",
        "密码" => "password",
        "2FA 密钥" => "secret",
        _ when label.StartsWith("邮箱", StringComparison.Ordinal) => "email",
        _ => "field"
    };

    public static bool OpenDirectory()
    {
        Write("logs.open_requested");
        if (!CanWrite && !Directory.Exists(DirectoryPath)) return false;
        try
        {
            Process.Start(new ProcessStartInfo(DirectoryPath) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            Write("logs.open_failed", error: ex);
            return false;
        }
    }
}
