using System;
using System.Windows;
using MintOtp.Services;

namespace MintOtp;

public partial class App : Application
{
    private SingleInstanceService? _instance;
    private void App_Startup(object sender, StartupEventArgs e)
    {
        _instance = new SingleInstanceService(Dispatcher);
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
        _instance?.Dispose();
        base.OnExit(e);
    }
}
