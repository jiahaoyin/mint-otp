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
    private readonly object _gate = new();
    private readonly string? _mirrorDirectory;
    private readonly string _session = Guid.NewGuid().ToString("N");
    private readonly string _version;
    private readonly byte[]? _fingerprintKey;
    private readonly Func<DateTimeOffset> _clock;
    private long _sequence;
    private int _failedWrites;

    public DiagnosticLog(string archiveDirectory, string? mirrorDirectory, string version, string fingerprintKeyPath,
        Func<DateTimeOffset>? clock = null)
    {
        ArchiveDirectory = Path.GetFullPath(archiveDirectory);
        _mirrorDirectory = mirrorDirectory is null ? null : Path.GetFullPath(mirrorDirectory);
        _version = version;
        _clock = clock ?? (() => DateTimeOffset.Now);
        _fingerprintKey = LoadFingerprintKey(fingerprintKeyPath);
    }

    public string ArchiveDirectory { get; }
    public bool CanWrite { get; private set; }
    public bool ArchiveAvailable { get; private set; }
    public bool MirrorAvailable { get; private set; }
    public string DirectoryPath => ArchiveAvailable || !MirrorAvailable ? ArchiveDirectory : _mirrorDirectory!;

    public string? Fingerprint(string text) => _fingerprintKey is null ? null :
        Convert.ToHexString(HMACSHA256.HashData(_fingerprintKey, Encoding.UTF8.GetBytes(text)))[..24];

    public void Write(string eventName, object? data = null, Exception? error = null)
    {
        lock (_gate)
        {
            var now = _clock();
            // Exception messages, file paths and Data can contain clipboard text. Store only code locations.
            var frames = error is null ? null : new StackTrace(error, false).GetFrames()
                .Select(frame => frame.GetMethod())
                .Select(method => method?.DeclaringType?.FullName + "." + method?.Name).ToArray();
            string line = JsonSerializer.Serialize(new
            {
                schema = 1, time = now.ToString("O"), level = error is null ? "info" : "error",
                session = _session, process = Environment.ProcessId, thread = Environment.CurrentManagedThreadId,
                sequence = ++_sequence, version = _version, @event = eventName, data,
                error = error is null ? null : new { type = error.GetType().FullName, code = error.HResult, frames },
                previousFailedWrites = _failedWrites
            }) + "\n";
            string name = $"mint-{now:yyyy-MM-dd}-{Environment.ProcessId}-{_session}.log";
            bool archived = TryAppend(ArchiveDirectory, name, line);
            ArchiveAvailable = archived;
            MirrorAvailable = _mirrorDirectory is not null && _mirrorDirectory != ArchiveDirectory &&
                TryAppend(_mirrorDirectory, name, line);
            CanWrite = archived || MirrorAvailable;
            _failedWrites = archived ? 0 : _failedWrites + 1;
        }
    }

    private static bool TryAppend(string directory, string name, string line)
    {
        try
        {
            CreatePrivateDirectory(directory);
            string path = Path.Combine(directory, name);
            using var stream = new FileStream(path, FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.Read);
            stream.Seek(0, SeekOrigin.End);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            byte[] bytes = Encoding.UTF8.GetBytes(line);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (IsStorageError(ex)) { return false; }
    }

    private byte[]? LoadFingerprintKey(string fingerprintKeyPath)
    {
        try
        {
            string path = Path.GetFullPath(fingerprintKeyPath);
            CreatePrivateDirectory(Path.GetDirectoryName(path)!);
            CreatePrivateDirectory(ArchiveDirectory);
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        using var existing = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (existing.Length != 32) return null;
                        byte[] stored = new byte[32];
                        existing.ReadExactly(stored);
                        return stored;
                    }
                    byte[] key = RandomNumberGenerator.GetBytes(32);
                    using var created = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    created.Write(key);
                    created.Flush(flushToDisk: true);
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    return key;
                }
                catch (IOException) when (attempt < 4) { Thread.Sleep(20); }
            }
        }
        catch (Exception ex) when (IsStorageError(ex)) { }
        return null;
    }

    private static void CreatePrivateDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static bool IsStorageError(Exception error) => error is IOException or
        UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException;
}

public static class AppLog
{
    private static DiagnosticLog? _log;
    private static readonly string DataDirectory = OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "MintOtp")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MintOtp");
    private static readonly string PlatformLogDirectory = OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "MintOtp")
        : Path.Combine(DataDirectory, "Logs");

    public static string ArchiveDirectory => _log?.ArchiveDirectory ?? PlatformLogDirectory;
    public static string DirectoryPath => _log?.DirectoryPath ?? ArchiveDirectory;
    public static bool CanWrite => _log?.CanWrite == true;
    public static string StorageStatus => _log?.ArchiveAvailable == true
        ? "日志可读写 · 更新后保留"
        : CanWrite ? "日志仅存应用目录，请检查存档目录权限" : "日志目录不可写，请检查权限或磁盘空间";

    public static void Initialize(string frontend, string? testDirectory = null)
    {
        string version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        string? mirror = testDirectory is null && OperatingSystem.IsWindows()
            ? Path.Combine(AppContext.BaseDirectory, "logs") : null;
        string archiveDirectory = testDirectory is null ? PlatformLogDirectory : Path.Combine(testDirectory, "Logs");
        string fingerprintKeyPath = Path.Combine(testDirectory ?? DataDirectory, "log-fingerprint.key");
        _log = new DiagnosticLog(archiveDirectory, mirror, version, fingerprintKeyPath);
        Write("app.started", new
        {
            frontend, os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            runtime = Environment.Version.ToString(), appDirectory = AppContext.BaseDirectory,
            fingerprintAvailable = Fingerprint("probe") is not null
        });
        Write("logs.storage_ready", new { archivePath = ArchiveDirectory, mirrorPath = mirror, archiveWritable = _log.ArchiveAvailable, mirrorWritable = _log.MirrorAvailable });
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Write("app.unhandled_exception", new { terminating = args.IsTerminating }, args.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
            Write("app.unobserved_task_exception", error: args.Exception);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Write("app.process_exit");
    }

    public static string? Fingerprint(string text) => _log?.Fingerprint(text);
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
        if (!CanWrite) return false;
        try
        {
            Process.Start(new ProcessStartInfo(DirectoryPath) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            Write("logs.open_failed", error: ex);
            return false;
        }
    }
}
