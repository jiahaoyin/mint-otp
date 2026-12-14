using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace MintOtp.Services;

public sealed class NativeWindowService : IDisposable
{
    private const int HotkeyMessage = 0x0312;
    private const int ShowHotkeyId = 0x4D01;
    private const int CopyHotkeyId = 0x4D02;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;
    private readonly Window _window;
    private readonly Action _copyCode;
    private readonly Action _showWindow;
    private HwndSource? _source;
    private nint _handle;
    private bool _showRegistered;
    private bool _copyRegistered;
    private bool _disposed;
    private Forms.NotifyIcon? _tray;
    private Icon? _trayIcon;

    public NativeWindowService(Window window, Action copyCode, Action showWindow)
    {
        _window = window;
        _copyCode = copyCode;
        _showWindow = showWindow;
    }

    public bool HotkeysRegistered => _showRegistered && _copyRegistered;

    public bool RegisterHotkeys()
    {
        if (_disposed) return false;
        if (_source == null)
        {
            _handle = new WindowInteropHelper(_window).Handle;
            if (_handle == nint.Zero) return false;
            _source = HwndSource.FromHwnd(_handle);
            _source?.AddHook(WindowProc);
        }
        var modifiers = ModAlt | ModControl | ModNoRepeat;
        if (!_showRegistered)
            _showRegistered = RegisterHotKey(_handle, ShowHotkeyId, modifiers, 0x20);
        if (!_copyRegistered)
            _copyRegistered = RegisterHotKey(_handle, CopyHotkeyId, modifiers, 0x43);
        AppLog.Write("hotkeys.registered", new { show = _showRegistered, copy = _copyRegistered });
        return HotkeysRegistered;
    }

    public void CreateTray(Action exitAction)
    {
        if (_disposed || _tray != null) return;
        _trayIcon = CreateAppIcon();
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("显示窗口", null, (_, _) => _window.Dispatcher.Invoke(_showWindow));
        menu.Items.Add("复制验证码", null, (_, _) => _window.Dispatcher.Invoke(_copyCode));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出 Mint", null, (_, _) => _window.Dispatcher.Invoke(exitAction));
        _tray = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "Mint · 验证码助手",
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => _window.Dispatcher.Invoke(_showWindow);
    }

    private static Icon CreateAppIcon()
    {
        var resource = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/MintOtp;component/Assets/Mint.ico"))
            ?? throw new InvalidOperationException("Mint icon resource is missing.");
        using var stream = resource.Stream;
        using var icon = new Icon(stream, Forms.SystemInformation.SmallIconSize);
        return (Icon)icon.Clone();
    }

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != HotkeyMessage || _disposed) return nint.Zero;
        if ((int)wParam == ShowHotkeyId)
        {
            if (_window.IsVisible && _window.WindowState != WindowState.Minimized)
                _window.Hide();
            else
                _showWindow();
            handled = true;
        }
        else if ((int)wParam == CopyHotkeyId)
        {
            _copyCode();
            handled = true;
        }
        return nint.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_showRegistered) UnregisterHotKey(_handle, ShowHotkeyId);
        if (_copyRegistered) UnregisterHotKey(_handle, CopyHotkeyId);
        _showRegistered = _copyRegistered = false;
        _source?.RemoveHook(WindowProc);
        _source = null;
        if (_tray != null)
        {
            _tray.Visible = false;
            var menu = _tray.ContextMenuStrip;
            _tray.Dispose();
            menu?.Dispose();
            _tray = null;
        }
        _trayIcon?.Dispose();
        _trayIcon = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint virtualKey);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hwnd, int id);
}
