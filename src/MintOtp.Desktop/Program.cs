using Avalonia;
using MintOtp.Services;

namespace MintOtp.Desktop;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--self-test", StringComparer.Ordinal))
        {
            var parsed = Core.ClipboardParser.Parse("demo@example.com-Pass!--JBSWY3DPEHPK3PXP---其他字符");
            if (!parsed.IsRecognized || parsed.Accounts[0].Otp?.Secret != "JBSWY3DPEHPK3PXP") Environment.Exit(2);
            if (Core.Totp.Generate(new("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Digits: 8), DateTimeOffset.FromUnixTimeSeconds(59)) != "94287082") Environment.Exit(3);
            Console.WriteLine("Mint shared core smoke test passed.");
            return;
        }
        AppLog.Initialize("avalonia");
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, evt) =>
            AppLog.Write("app.dispatcher_exception", error: evt.Exception);
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        catch (Exception ex) { AppLog.Write("app.startup_failed", error: ex); throw; }
        finally { AppLog.Write("app.exiting"); }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect();
}
