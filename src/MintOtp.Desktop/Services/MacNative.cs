using System.Runtime.InteropServices;
using Avalonia.Threading;
using MintOtp.Services;

namespace MintOtp.Desktop.Services;

/// <summary>Small native bridge: pasteboard change count and Carbon hotkeys only.</summary>
public sealed class MacNative : IDisposable
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    private static readonly nint GeneralPasteboard = OperatingSystem.IsMacOS() ? sel_registerName("generalPasteboard") : 0;
    private static readonly nint ChangeCount = OperatingSystem.IsMacOS() ? sel_registerName("changeCount") : 0;
    private readonly Handler _handler;
    private readonly Action _show, _copy;
    private nint _handlerRef, _showRef, _copyRef;
    private bool _disposed;

    public static long PasteboardChangeCount()
    {
        if (!OperatingSystem.IsMacOS()) return -1;
        nint pasteboard = SendPointer(objc_getClass("NSPasteboard"), GeneralPasteboard);
        return pasteboard == 0 ? -1 : SendInteger(pasteboard, ChangeCount);
    }
    public MacNative(Action show, Action copy)
    {
        _show = show; _copy = copy; _handler = OnHotkey;
    }
    public bool RegisterHotkeys()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        var eventType = new EventType { Class = 0x6b657962, Kind = 6 };
        int install = InstallEventHandler(GetApplicationEventTarget(), _handler, 1, ref eventType, 0, out _handlerRef);
        if (install != 0) { AppLog.Write("hotkeys.install_failed", new { code = install }); return false; }
        // Control + Option; no accessibility/input monitoring permission is required.
        uint modifiers = (1u << 12) | (1u << 11);
        int show = RegisterEventHotKey(49, modifiers, new HotKeyId { Signature = 0x4d494e54, Id = 1 }, GetApplicationEventTarget(), 0, out _showRef);
        int copy = RegisterEventHotKey(8, modifiers, new HotKeyId { Signature = 0x4d494e54, Id = 2 }, GetApplicationEventTarget(), 0, out _copyRef);
        AppLog.Write("hotkeys.registered", new { showCode = show, copyCode = copy });
        return show == 0 && copy == 0;
    }
    private int OnHotkey(nint next, nint evt, nint data)
    {
        if (_disposed) return 0;
        int error = GetEventParameter(evt, 0x2d2d2d2d, 0x686b6964, 0, 8, 0, out var key);
        if (error == 0 && key.Signature == 0x4d494e54)
            Dispatcher.UIThread.Post(key.Id == 1 ? _show : _copy);
        return 0;
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_showRef != 0) UnregisterEventHotKey(_showRef);
        if (_copyRef != 0) UnregisterEventHotKey(_copyRef);
        if (_handlerRef != 0) RemoveEventHandler(_handlerRef);
    }
    [StructLayout(LayoutKind.Sequential)] private struct EventType { public uint Class, Kind; }
    [StructLayout(LayoutKind.Sequential)] private struct HotKeyId { public uint Signature, Id; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Handler(nint next, nint evt, nint data);
    [DllImport(ObjC)] private static extern nint objc_getClass(string name);
    [DllImport(ObjC)] private static extern nint sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern nint SendPointer(nint receiver, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern long SendInteger(nint receiver, nint selector);
    [DllImport(Carbon)] private static extern nint GetApplicationEventTarget();
    [DllImport(Carbon)] private static extern int InstallEventHandler(nint target, Handler handler, uint count, ref EventType types, nint data, out nint result);
    [DllImport(Carbon)] private static extern int RegisterEventHotKey(uint key, uint modifiers, HotKeyId id, nint target, uint options, out nint result);
    [DllImport(Carbon)] private static extern int GetEventParameter(nint evt, uint name, uint type, nint actualType, nuint size, nint actualSize, out HotKeyId value);
    [DllImport(Carbon)] private static extern int UnregisterEventHotKey(nint hotkey);
    [DllImport(Carbon)] private static extern int RemoveEventHandler(nint handler);
}
