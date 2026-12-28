using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using MintOtp.Services;

internal static class Program
{
    private static int _checks;
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--lock")
        {
            var host = new Window();
            var handle = new WindowInteropHelper(host).EnsureHandle();
            for (int attempt = 0; !OpenClipboard(handle); attempt++)
            {
                if (attempt > 100) return 2;
                Thread.Sleep(20);
            }
            Console.WriteLine("LOCKED"); Console.Out.Flush();
            Thread.Sleep(int.Parse(args[1]));
            if (args.Length == 3) WriteWhileLocked(args[2]);
            CloseClipboard();
            return 0;
        }
        AppLog.Initialize("clipboard-contention-test", System.IO.Path.Combine(Environment.CurrentDirectory, "artifacts", "clipboard-qa", "diagnostics"));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new Window { Width = 220, Height = 100, ShowInTaskbar = false, Title = "Mint clipboard test" };
        int exit = 1;
        window.Loaded += async (_, _) =>
        {
            AppLog.Ready();
            ClipboardMonitor? monitor = null;
            DataObject? snapshot = null;
            uint lastTestSequence = 0;
            try
            {
                // Materialize every existing clipboard format without logging contents.
                var original = await ClipboardAction(Clipboard.GetDataObject);
                snapshot = new DataObject();
                if (original is not null)
                    foreach (string format in original.GetFormats(false))
                        if (original.GetData(format, false) is { } data) snapshot.SetData(format, data, false);
                monitor = new ClipboardMonitor(window, TimeSpan.FromMilliseconds(350)) { Enabled = true };
                int observed = 0, statuses = 0; string? received = null; bool manual = false;
                monitor.TextReceived += (_, evt) => { observed++; received = evt.Text; manual = evt.IsManual; };
                monitor.StatusChanged += (_, _) => statuses++;
                Check(await monitor.CopyAsync("mint-test-baseline") == ClipboardCopyResult.Success, "Native copy succeeds");
                lastTestSequence = GetClipboardSequenceNumber();
                await Task.Delay(120);
                Check(observed == 0, "Own writes never re-enter recognition");

                using (var locker = await Lock(1200))
                {
                    var elapsed = Stopwatch.StartNew();
                    Check(await monitor.CopyAsync("mint-after-contention") == ClipboardCopyResult.Success, "Copy retries through 1.2 second contention");
                    lastTestSequence = GetClipboardSequenceNumber();
                    Check(elapsed.ElapsedMilliseconds >= 800, "Copy actually encountered the lock");
                }
                Check(await ClipboardAction(Clipboard.GetText) == "mint-after-contention", "Retry persists exact UnicodeText");
                Check(statuses == 0, "Transient contention produces no busy warnings");
                Check(observed == 0, "Retried own copy is ignored");
                using (var locker = await Lock(700))
                {
                    var started = Stopwatch.StartNew();
                    Check(await monitor.CopyAsync(() => started.ElapsedMilliseconds < 500 ? "old-period" : "new-period") == ClipboardCopyResult.Success,
                        "Dynamic copy succeeds across period boundary");
                    lastTestSequence = GetClipboardSequenceNumber();
                }
                Check(await ClipboardAction(Clipboard.GetText) == "new-period", "Clipboard retry refreshes expiring code");

                using (var locker = await Lock(1200))
                {
                    monitor.ReadNow();
                    await Task.Delay(300);
                    Check(observed == 0, "Read yields while clipboard locked");
                    await WaitFor(() => observed == 1);
                    Check(received == "new-period" && manual, "Manual read completes after lock release");
                }
                monitor.Enabled = false;
                observed = 0;
                using (var locker = await Lock(800))
                {
                    var oldCopy = monitor.CopyAsync("mint-stale-click");
                    await Task.Delay(60);
                    var newCopy = monitor.CopyAsync("mint-newest-click");
                    Check(await oldCopy == ClipboardCopyResult.Superseded, "New copy cancels stale pending click");
                    Check(await newCopy == ClipboardCopyResult.Success, "Newest pending click wins");
                    lastTestSequence = GetClipboardSequenceNumber();
                }
                Check(await ClipboardAction(Clipboard.GetText) == "mint-newest-click", "Newest content retained");

                using (var locker = await Lock(800, "mint-external-copy"))
                {
                    var pending = monitor.CopyAsync("must-not-overwrite-external");
                    Check(await pending == ClipboardCopyResult.Superseded, "New external clipboard content cancels pending write");
                    lastTestSequence = GetClipboardSequenceNumber();
                }
                Check(await ClipboardAction(Clipboard.GetText) == "mint-external-copy", "External clipboard is not overwritten");

                monitor.Enabled = true; observed = 0;
                using (var locker = await Lock(900, "JBSWY3DPEHPK3PXP"))
                {
                    // Only the external sequence change should emit a new automatic event.
                    await WaitFor(() => received == "JBSWY3DPEHPK3PXP" && observed > 0);
                    lastTestSequence = GetClipboardSequenceNumber();
                    Check(!manual, "Automatic event distinguished from manual read");
                }
                int delivered = observed;
                await Task.Delay(1200);
                Check(observed == delivered, "Recovery polling never duplicates recognition");

                monitor.Enabled = false;
                Check(await monitor.CopyAsync("mint-clear-after-delay", true) == ClipboardCopyResult.Success, "Timed-clear copy succeeds");
                lastTestSequence = GetClipboardSequenceNumber();
                await Task.Delay(550);
                Check(!await ClipboardAction(Clipboard.ContainsText), "Still-owned content is cleared");
                lastTestSequence = GetClipboardSequenceNumber();
                Check(await monitor.CopyAsync("mint-identical-external", true) == ClipboardCopyResult.Success, "Second timed-clear copy succeeds");
                using (var external = await Lock(0, "mint-identical-external")) await external.WaitForExitAsync();
                lastTestSequence = GetClipboardSequenceNumber();
                await Task.Delay(550);
                Check(await ClipboardAction(Clipboard.GetText) == "mint-identical-external", "New external copy with identical text is not cleared");
                monitor.Dispose(); monitor = null;
                Check(await ClipboardAction(Clipboard.GetText) == "mint-identical-external", "Native text persists without an OLE owner");
                string diagnostics = string.Join("\n", System.IO.Directory.GetFiles(AppLog.ArchiveDirectory, "*.log").Select(System.IO.File.ReadAllText));
                Check(diagnostics.Contains("clipboard.read_busy_retry"), "Detailed read retries are recorded with logging enabled");
                Check(diagnostics.Contains("clipboard.write_succeeded"), "Successful recovery writes are recorded");
                Check(!diagnostics.Contains("JBSWY3DPEHPK3PXP") && !diagnostics.Contains("mint-newest-click"), "Clipboard logging omits copied values");
                Console.WriteLine($"Clipboard contention verification: {_checks} passed, 0 failed.");
                exit = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                monitor?.Dispose();
                // Do not restore over anything copied by the user during verification.
                if (snapshot is not null && lastTestSequence != 0 && GetClipboardSequenceNumber() == lastTestSequence)
                {
                    try { Clipboard.SetDataObject(snapshot, true); }
                    catch (ExternalException) { }
                }
                window.Close(); app.Shutdown();
            }
        };
        app.Run(window);
        return exit;
    }
    private static async Task<Process> Lock(int milliseconds, string? replace = null)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        info.ArgumentList.Add("--lock"); info.ArgumentList.Add(milliseconds.ToString());
        if (replace is not null) info.ArgumentList.Add(replace);
        var process = Process.Start(info)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        if (await process.StandardOutput.ReadLineAsync(timeout.Token) != "LOCKED") throw new InvalidOperationException("Test lock acquisition failed");
        return process;
    }
    private static async Task WaitFor(Func<bool> predicate)
    {
        var started = Stopwatch.StartNew();
        while (!predicate()) { if (started.Elapsed > TimeSpan.FromSeconds(7)) throw new TimeoutException("Clipboard did not recover"); await Task.Delay(35); }
    }
    private static async Task<T> ClipboardAction<T>(Func<T> action)
    {
        for (int i = 0; ; i++)
        {
            try { return action(); }
            catch (ExternalException) when (i < 20) { await Task.Delay(100); }
        }
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        _checks++;
    }
    private static void WriteWhileLocked(string value)
    {
        nint memory = GlobalAlloc(0x0042, (nuint)((value.Length + 1) * 2));
        nint pointer = GlobalLock(memory);
        Marshal.Copy(value.ToCharArray(), 0, pointer, value.Length);
        GlobalUnlock(memory);
        EmptyClipboard();
        if (SetClipboardData(13, memory) == 0) throw new InvalidOperationException("Test external copy failed");
    }
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
}
