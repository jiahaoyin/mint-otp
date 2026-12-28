using System;
using System.Windows;
using MintOtp.Services;

namespace MintOtp;

public partial class App : Application
{
    private SingleInstanceService? _instance;
    private void App_Startup(object sender, StartupEventArgs e)
    {
        AppLog.StartupStep("instance.check");
        _instance = new SingleInstanceService(Dispatcher);
        AppLog.Write("instance.checked", new { primary = _instance.IsPrimary });
        if (!_instance.IsPrimary)
        {
            AppLog.StartupStep("instance.activate");
            _instance.RequestActivation();
            AppLog.Ready(redirected: true);
            Shutdown();
            return;
        }
        AppLog.StartupStep("window.create");
        var window = new MainWindow();
        MainWindow = window;
        AppLog.StartupStep("window.show");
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
