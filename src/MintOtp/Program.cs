using System;
using MintOtp.Services;

namespace MintOtp;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) => UpdateInstaller.IsWorker(args) ? UpdateInstaller.RunWorker() : AppLog.Run("windows-wpf", Start);

    private static int Start()
    {
        AppLog.StartupStep("wpf.application");
        var app = new App();
        app.DispatcherUnhandledException += (_, args) => AppLog.Write("app.dispatcher_exception", error: args.Exception);
        AppLog.StartupStep("wpf.resources");
        app.InitializeComponent();
        AppLog.StartupStep("wpf.dispatcher");
        return app.Run();
    }
}
