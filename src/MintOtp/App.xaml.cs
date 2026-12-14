using System;
using System.Windows;
using MintOtp.Services;

namespace MintOtp;

public partial class App : Application
{
    private SingleInstanceService? _instance;
    private void App_Startup(object sender, StartupEventArgs e)
    {
        AppLog.Initialize("windows-wpf");
        DispatcherUnhandledException += (_, args) => AppLog.Write("app.dispatcher_exception", error: args.Exception);
        _instance = new SingleInstanceService(Dispatcher);
        AppLog.Write("instance.checked", new { primary = _instance.IsPrimary });
        if (!_instance.IsPrimary)
        {
            _instance.RequestActivation();
            Shutdown();
            return;
        }
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        _instance.Listen(window.RestoreWindow);
    }
    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Write("app.exiting", new { exitCode = e.ApplicationExitCode });
        _instance?.Dispose();
        base.OnExit(e);
    }
}
