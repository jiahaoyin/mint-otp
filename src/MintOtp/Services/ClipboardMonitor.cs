using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace MintOtp.Services;

/// <summary>Event-driven clipboard monitoring. Clipboard content is never persisted.</summary>
public sealed class ClipboardMonitor : IDisposable
{
    private const int ClipboardUpdateMessage = 0x031D;
    private const uint UnicodeTextFormat = 13;
    private const int MaximumTextLength = 128 * 1024;
    private readonly Window _window;
    private readonly DispatcherTimer _readTimer;
    private readonly DispatcherTimer _clearTimer;
    private readonly DispatcherTimer _recoveryTimer;
    private readonly TimeSpan _clearDelay;
    private static readonly int[] RetryDelays = { 40, 70, 110, 170, 250, 350, 450, 600, 750, 900, 1000 };
    private HwndSource? _source;
    private nint _handle;
    private bool _enabled = true;
    private bool _disposed;
    private bool _manualRead;
    private int _readAttempt;
    private uint _ownSequence;
    private uint _clearSequence;
    private uint _lastReadSequence;
    private string? _textToClear;
    private CancellationTokenSource? _copyCancellation;
    private bool _writing;

    public ClipboardMonitor(Window window, TimeSpan? clearDelay = null)
    {
        _window = window;
        _clearDelay = clearDelay ?? TimeSpan.FromSeconds(30);
        AppLog.Write("clipboard.monitor_created", new { enabled = _enabled, clearAfter = _clearDelay.TotalSeconds });
        _readTimer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher);
        _readTimer.Tick += OnReadTimer;
        _clearTimer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
        {
            Interval = _clearDelay
        };
        _clearTimer.Tick += OnClearTimer;
        _recoveryTimer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _recoveryTimer.Tick += (_, _) =>
        {
            uint sequence = GetClipboardSequenceNumber();
            if (_enabled && !_readTimer.IsEnabled && !_writing && sequence != _ownSequence && sequence != _lastReadSequence)
            {
                AppLog.Write("clipboard.recovery_detected", new { sequence });
                ScheduleRead(false);
            }
        };
        _recoveryTimer.Start();
        _window.SourceInitialized += OnSourceInitialized;
        if (new WindowInteropHelper(window).Handle != nint.Zero)
            Attach();
    }

    public event EventHandler<ClipboardTextEventArgs>? TextReceived;
    public event EventHandler<string>? StatusChanged;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            AppLog.Write("clipboard.monitor_state_changed", new { enabled = value });
            if (!value && !_manualRead)
                _readTimer.Stop();
        }
    }

    public void ReadNow()
    {
        if (_disposed) return;
        AppLog.Write("clipboard.manual_read_requested");
        ScheduleRead(manual: true);
    }

    public Task<ClipboardCopyResult> CopyAsync(string text, bool clearAfter30Seconds = false) =>
        CopyAsync(() => text, clearAfter30Seconds);

    public async Task<ClipboardCopyResult> CopyAsync(Func<string?> getText, bool clearAfter30Seconds = false)
    {
        if (_disposed) return ClipboardCopyResult.Failed;
        _copyCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _copyCancellation = cancellation;
        uint expectedSequence = GetClipboardSequenceNumber();
        _readTimer.Stop();
        _manualRead = false;
        _clearTimer.Stop();
        _textToClear = null;
        int retries = 0;
        try
        {
            for (int attempt = 0; attempt <= RetryDelays.Length; attempt++)
            {
                if (_disposed || cancellation.IsCancellationRequested) return ClipboardCopyResult.Superseded;
                if (GetClipboardSequenceNumber() != expectedSequence) return ClipboardCopyResult.Superseded;
                string? text;
                try { text = getText(); }
                catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
                {
                    AppLog.Write("clipboard.write_value_failed", new { code = ex.HResult }, ex);
                    return ClipboardCopyResult.Failed;
                }
                if (string.IsNullOrEmpty(text) || text.Contains('\0'))
                {
                    AppLog.Write("clipboard.write_value_rejected", new { empty = string.IsNullOrEmpty(text), containsNull = text?.Contains('\0') == true });
                    return ClipboardCopyResult.Failed;
                }
                var result = TryWriteText(text, expectedSequence);
                if (result == ClipboardCopyResult.Success)
                {
                    _clearTimer.Stop();
                    _textToClear = clearAfter30Seconds ? text : null;
                    if (clearAfter30Seconds)
                    {
                        _clearSequence = _ownSequence;
                        _clearTimer.Interval = _clearDelay;
                        _clearTimer.Start();
                    }
                    AppLog.Write("clipboard.write_succeeded", new { retries, clearAfter = clearAfter30Seconds });
                    return result;
                }
                if (result == ClipboardCopyResult.Superseded)
                {
                    AppLog.Write("clipboard.write_superseded", new { retries });
                    return result;
                }
                retries++;
                if (attempt < RetryDelays.Length) await Task.Delay(RetryDelays[attempt], cancellation.Token);
            }
            AppLog.Write("clipboard.write_failed", new { retries });
            return ClipboardCopyResult.Failed;
        }
        catch (OperationCanceledException)
        {
            AppLog.Write("clipboard.write_cancelled", new { retries });
            return ClipboardCopyResult.Superseded;
        }
        finally
        {
            if (ReferenceEquals(_copyCancellation, cancellation)) _copyCancellation = null;
            cancellation.Dispose();
        }
    }

    private ClipboardCopyResult TryWriteText(string text, uint expectedSequence)
    {
        // CF_UNICODETEXT is copied directly. No OLE delayed rendering or clipboard
        // persistence flush is needed; ownership transfers only on successful Set.
        nint memory = GlobalAlloc(0x0042, (nuint)((text.Length + 1) * sizeof(char)));
        if (memory == 0) return ClipboardCopyResult.Failed;
        try
        {
            nint pointer = GlobalLock(memory);
            if (pointer == 0) return ClipboardCopyResult.Failed;
            try { Marshal.Copy(text.ToCharArray(), 0, pointer, text.Length); }
            finally { GlobalUnlock(memory); }
            if (!OpenClipboard(_handle)) return ClipboardCopyResult.Failed;
            _writing = true;
            bool committed = false;
            try
            {
                if (GetClipboardSequenceNumber() != expectedSequence) return ClipboardCopyResult.Superseded;
                if (!EmptyClipboard()) return ClipboardCopyResult.Failed;
                if (SetClipboardData(UnicodeTextFormat, memory) == 0) return ClipboardCopyResult.Failed;
                memory = 0; // Windows owns the allocation now.
                committed = true;
                return ClipboardCopyResult.Success;
            }
            finally
            {
                CloseClipboard();
                // Windows may advance the generation on CloseClipboard, after the
                // final format is committed. Remember that completed generation.
                if (committed && GetClipboardOwner() == _handle)
                    _ownSequence = _lastReadSequence = GetClipboardSequenceNumber();
                _writing = false;
            }
        }
        finally { if (memory != 0) GlobalFree(memory); }
    }
    private void OnSourceInitialized(object? sender, EventArgs e) => Attach();

    private void Attach()
    {
        if (_disposed || _source != null) return;
        _handle = new WindowInteropHelper(_window).Handle;
        _source = HwndSource.FromHwnd(_handle);
        _source?.AddHook(WindowProc);
        if (!AddClipboardFormatListener(_handle))
        {
            AppLog.Write("clipboard.listener_failed", new { code = Marshal.GetLastWin32Error() });
            StatusChanged?.Invoke(this, "剪贴板监听未能启动，仍可手动粘贴解析");
        }
        else AppLog.Write("clipboard.listener_started");
    }

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == ClipboardUpdateMessage && !_disposed && _enabled && !_writing)
        {
            var sequence = GetClipboardSequenceNumber();
            if (sequence != _ownSequence || _ownSequence == 0)
                ScheduleRead(manual: false);
        }
        return nint.Zero;
    }

    private void ScheduleRead(bool manual)
    {
        bool previousManual = _manualRead && _readTimer.IsEnabled;
        _readTimer.Stop();
        _manualRead = manual || previousManual;
        _readAttempt = 0;
        _readTimer.Interval = TimeSpan.FromMilliseconds(30);
        _readTimer.Start();
    }

    private void OnReadTimer(object? sender, EventArgs e)
    {
        _readTimer.Stop();
        if (_disposed || (!_enabled && !_manualRead)) return;
        var sequence = GetClipboardSequenceNumber();
        if (!_manualRead && sequence != 0 && (sequence == _ownSequence || sequence == _lastReadSequence)) return;

        var result = TryReadUnicodeText(out var text, out uint readSequence);
        if (result == ReadResult.Busy)
        {
            if (_readAttempt < RetryDelays.Length)
            {
                int delay = RetryDelays[_readAttempt++];
                AppLog.Write("clipboard.read_busy_retry", new { attempt = _readAttempt, delayMilliseconds = delay, manual = _manualRead });
                _readTimer.Interval = TimeSpan.FromMilliseconds(delay);
                _readTimer.Start();
            }
            else
            {
                AppLog.Write("clipboard.read_busy_exhausted", new { attempts = _readAttempt, manual = _manualRead });
                if (_manualRead) StatusChanged?.Invoke(this, "剪贴板仍被其他程序占用，后台会继续恢复监听");
                _manualRead = false;
            }
            return;
        }
        bool manual = _manualRead;
        _manualRead = false;
        _lastReadSequence = readSequence;
        if (result == ReadResult.TooLarge)
        {
            AppLog.Write("clipboard.read_rejected", new { reason = "too-large", manual });
            if (manual) StatusChanged?.Invoke(this, "内容超过 128 KiB，请分批粘贴");
            return;
        }
        if (result == ReadResult.Text && !string.IsNullOrWhiteSpace(text))
        {
            AppLog.Write("clipboard.read_succeeded", new { sequence = readSequence, manual, characters = text!.Length });
            TextReceived?.Invoke(this, new ClipboardTextEventArgs(text!, manual));
        }
        else if (manual)
        {
            AppLog.Write("clipboard.read_empty", new { sequence = readSequence });
            StatusChanged?.Invoke(this, "剪贴板里还没有可解析的文本");
        }
    }

    private void OnClearTimer(object? sender, EventArgs e)
    {
        _clearTimer.Stop();
        var expected = _textToClear;
        _textToClear = null;
        if (_disposed || expected == null || _clearSequence != GetClipboardSequenceNumber()) return;

        // Read, compare and clear while holding the same clipboard lock, so a copy from
        // another app cannot slip between the comparison and EmptyClipboard.
        if (!OpenClipboard(_handle)) return;
        bool cleared = false;
        try
        {
            if (_clearSequence != GetClipboardSequenceNumber()) return;
            if (ReadUnicodeTextWhileOpen(out var text) != ReadResult.Text || text != expected) return;
            if (EmptyClipboard())
            {
                _ownSequence = GetClipboardSequenceNumber();
                cleared = true;
            }
        }
        finally
        {
            CloseClipboard();
        }
        if (cleared) AppLog.Write("clipboard.delayed_clear_succeeded");
    }

    private ReadResult TryReadUnicodeText(out string? text, out uint sequence)
    {
        text = null;
        sequence = 0;
        if (!OpenClipboard(_handle)) return ReadResult.Busy;
        try
        {
            var result = ReadUnicodeTextWhileOpen(out text);
            sequence = GetClipboardSequenceNumber();
            return result;
        }
        finally { CloseClipboard(); }
    }

    private static ReadResult ReadUnicodeTextWhileOpen(out string? text)
    {
        text = null;
        if (!IsClipboardFormatAvailable(UnicodeTextFormat)) return ReadResult.NoText;
        var data = GetClipboardData(UnicodeTextFormat);
        if (data == nint.Zero) return ReadResult.Busy;
        var size = GlobalSize(data).ToUInt64();
        if (size > (MaximumTextLength + 1UL) * sizeof(char)) return ReadResult.TooLarge;
        if (size < sizeof(char)) return ReadResult.NoText;
        var pointer = GlobalLock(data);
        if (pointer == nint.Zero) return ReadResult.Busy;
        try
        {
            var raw = Marshal.PtrToStringUni(pointer, checked((int)(size / sizeof(char)))) ?? "";
            var terminator = raw.IndexOf('\0');
            text = terminator < 0 ? raw : raw[..terminator];
            return text.Length > MaximumTextLength ? ReadResult.TooLarge : ReadResult.Text;
        }
        finally { GlobalUnlock(data); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppLog.Write("clipboard.monitor_disposed");
        _window.SourceInitialized -= OnSourceInitialized;
        _readTimer.Stop();
        _readTimer.Tick -= OnReadTimer;
        _clearTimer.Stop();
        _clearTimer.Tick -= OnClearTimer;
        _textToClear = null;
        _copyCancellation?.Cancel();
        _recoveryTimer.Stop();
        if (_source != null)
        {
            RemoveClipboardFormatListener(_handle);
            _source.RemoveHook(WindowProc);
            _source = null;
        }
    }

    private enum ReadResult { NoText, Text, Busy, TooLarge }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint newOwner);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint GlobalSize(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint memory);
}

public sealed class ClipboardTextEventArgs(string text, bool isManual) : EventArgs
{
    public string Text { get; } = text;
    public bool IsManual { get; } = isManual;
}

public enum ClipboardCopyResult { Success, Superseded, Failed }
