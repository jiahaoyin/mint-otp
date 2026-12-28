using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using MintOtp.Services;

namespace MintOtp.Desktop;

public partial class App : Application
{
    private TrayIcon? _tray;
    public override void Initialize()
    {
        // Accessing UIThread before platform setup creates a dispatcher without the macOS event loop.
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, evt) =>
            AppLog.Write("app.dispatcher_exception", error: evt.Exception);
        AppLog.StartupStep("avalonia.resources");
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            AppLog.StartupStep("window.create");
            var window = new MainWindow();
            desktop.MainWindow = window;
            window.Closed += (_, _) => desktop.Shutdown();
            AppLog.StartupStep("tray.create");
            var menu = new NativeMenu();
            AddMenu(menu, "显示窗口", () => window.RestoreWindow());
            AddMenu(menu, "复制验证码", window.CopyCurrentCode);
            AddMenu(menu, "切换迷你窗口", window.ToggleCompact);
            menu.Items.Add(new NativeMenuItemSeparator());
            AddMenu(menu, "退出 Mint", () => desktop.Shutdown());
            using var icon = AssetLoader.Open(new Uri("avares://Mint/Assets/Mint.png"));
            _tray = new TrayIcon { Icon = new WindowIcon(icon), ToolTipText = "Mint · 验证码助手", Menu = menu, IsVisible = true };
            _tray.Clicked += (_, _) => window.RestoreWindow();
            TrayIcon.SetIcons(this, new TrayIcons { _tray });
            if (this.TryGetFeature<IActivatableLifetime>() is { } activatable)
                activatable.Activated += (_, evt) => { if (evt.Kind == ActivationKind.Reopen) window.RestoreWindow(); };
            desktop.Exit += (_, _) => { window.DisposeServices(); _tray.Dispose(); };
            AppLog.StartupStep("window.show");
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static void AddMenu(NativeMenu menu, string label, Action action)
    {
        var item = new NativeMenuItem(label);
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }
}
