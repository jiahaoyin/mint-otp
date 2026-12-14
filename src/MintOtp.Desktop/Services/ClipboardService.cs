using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using MintOtp.Core;
using MintOtp.Services;

namespace MintOtp.Desktop.Services;

public sealed class ClipboardService : IDisposable
{
    private readonly Window _window;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _busy, _disposed;
    private long _version = -1, _ownVersion = -1;
    private string? _lastText, _ownText;
    private CancellationTokenSource? _clear;
    private string? _lastReadError;
    public bool Enabled { get; set; } = true;
    public event Action<string, bool>? TextReceived;
    public event Action<string>? StatusChanged;

    public ClipboardService(Window window)
    {
        _window = window;
        _timer.Tick += async (_, _) => { if (Enabled) await ReadAsync(false); };
    }
    public void Start()
    {
        AppLog.Write("clipboard.monitor_started", new { enabled = Enabled, pollMilliseconds = _timer.Interval.TotalMilliseconds });
        _timer.Start();
    }
    public async Task ReadAsync(bool manual = true)
    {
        if (_disposed || _busy) return;
        var clipboard = TopLevel.GetTopLevel(_window)?.Clipboard;
        if (clipboard is null) return;
        _busy = true;
        try
        {
            long version = GetVersion();
            if (!manual && version >= 0 && (version == _version || version == _ownVersion)) return;
            string? text = await clipboard.TryGetTextAsync();
            if (_lastReadError is { } previousError)
            {
                AppLog.Write("clipboard.read_recovered", new { previousError });
                _lastReadError = null;
            }
            if (_disposed || (!manual && !Enabled)) return;
            if (version >= 0 && GetVersion() != version) return;
            _version = version;
            if (string.IsNullOrWhiteSpace(text))
            {
                _lastText = null;
                if (manual) AppLog.Write("clipboard.read_empty", new { version });
                if (manual) StatusChanged?.Invoke("剪贴板中没有可解析的文本");
                return;
            }
            if (text.Length > ClipboardParser.MaximumInputBytes)
            {
                AppLog.Write("clipboard.read_rejected", new { reason = "too-large", characters = text.Length, manual });
                if (manual) StatusChanged?.Invoke("内容超过 128 KiB，请分批粘贴");
                return;
            }
            bool unchanged = text == _lastText;
            _lastText = text;
            // With a native generation number, a new generation is a fresh external
            // copy even when its text matches one we wrote earlier.
            if (!manual && version < 0 && (unchanged || text == _ownText)) return;
            AppLog.Write("clipboard.read_succeeded", new { version, characters = text.Length, manual });
            TextReceived?.Invoke(text, manual);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or NotSupportedException)
        {
            string errorType = ex.GetType().FullName ?? ex.GetType().Name;
            if (_lastReadError != errorType)
            {
                AppLog.Write("clipboard.read_failed", new { manual }, ex);
                _lastReadError = errorType;
            }
            if (manual) StatusChanged?.Invoke("剪贴板暂时不可用，请重试");
        }
        finally { _busy = false; }
    }

    public async Task<bool> CopyAsync(string text, bool clearAfter30Seconds)
    {
        if (_disposed || string.IsNullOrEmpty(text)) return false;
        var clipboard = TopLevel.GetTopLevel(_window)?.Clipboard;
        if (clipboard is null) { AppLog.Write("clipboard.write_failed", new { reason = "clipboard-unavailable" }); return false; }
        try
        {
            _ownText = text;
            await clipboard.SetTextAsync(text);
            _ownVersion = GetVersion();
            _version = _ownVersion;
            _lastText = text;
            _clear?.Cancel(); _clear?.Dispose(); _clear = null;
            if (clearAfter30Seconds)
            {
                _clear = new CancellationTokenSource();
                _ = ClearLater(clipboard, text, _ownVersion, _clear.Token);
            }
            AppLog.Write("clipboard.write_succeeded", new { clearAfter = clearAfter30Seconds });
            return true;
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or NotSupportedException)
        { AppLog.Write("clipboard.write_failed", error: ex); return false; }
    }
    private async Task ClearLater(IClipboard clipboard, string expected, long version, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            if (_disposed || token.IsCancellationRequested || (version >= 0 && GetVersion() != version)) return;
            if (await clipboard.TryGetTextAsync() != expected || token.IsCancellationRequested) return;
            if (version >= 0 && GetVersion() != version) return;
            await clipboard.ClearAsync();
            _ownVersion = _version = GetVersion();
            AppLog.Write("clipboard.delayed_clear_succeeded");
        }
        catch (Exception ex) when (ex is OperationCanceledException or ExternalException or InvalidOperationException or NotSupportedException)
        {
            if (ex is not OperationCanceledException) AppLog.Write("clipboard.delayed_clear_failed", error: ex);
        }
    }
    private static long GetVersion()
    {
        if (OperatingSystem.IsMacOS()) return MacNative.PasteboardChangeCount();
        if (OperatingSystem.IsWindows()) return GetClipboardSequenceNumber();
        return -1;
    }
    public void Dispose()
    {
        _disposed = true; _timer.Stop(); _clear?.Cancel(); _clear?.Dispose();
        _lastText = _ownText = null;
        AppLog.Write("clipboard.monitor_disposed");
    }
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
}
