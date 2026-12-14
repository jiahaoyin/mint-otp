using System;
using System.Threading;
using System.Windows.Threading;

namespace MintOtp.Services;

/// <summary>Ask the owning UI thread to restore its WPF window; never show a hidden HWND externally.</summary>
public sealed class SingleInstanceService : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly Dispatcher _dispatcher;
    private RegisteredWaitHandle? _wait;
    private volatile bool _disposed;

    public SingleInstanceService(Dispatcher dispatcher, string instanceName = "MintOtp.Desktop.v1")
    {
        _dispatcher = dispatcher;
        // Create the event before claiming ownership, so a second launch during startup
        // can leave a signal for the owner even before its window has been created.
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\" + instanceName + ".Activate");
        _mutex = new Mutex(false, "Local\\" + instanceName);
        try { IsPrimary = _mutex.WaitOne(0); }
        catch (AbandonedMutexException) { IsPrimary = true; }
    }

    public bool IsPrimary { get; }

    public void Listen(Action restore)
    {
        if (!IsPrimary || _disposed || _wait is not null) return;
        _wait = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) =>
        {
            if (_disposed || _dispatcher.HasShutdownStarted) return;
            _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                if (!_disposed) restore();
            }));
        }, null, Timeout.Infinite, false);
    }

    public void RequestActivation()
    {
        if (!_disposed)
        {
            AppLog.Write("instance.activation_requested");
            _activate.Set();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wait?.Unregister(null);
        _activate.Dispose();
        if (IsPrimary) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
