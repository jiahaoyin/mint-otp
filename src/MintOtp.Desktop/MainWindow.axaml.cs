using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using MintOtp.Core;
using MintOtp.Desktop.Services;
using MintOtp.Services;

namespace MintOtp.Desktop;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private ClipboardService? _clipboard;
    private MacNative? _native;
    private IReadOnlyList<ParsedAccount> _accounts = Array.Empty<ParsedAccount>();
    private ParsedAccount? _current;
    private bool _disposed, _syncing, _started;
    private long _lastSecond = -1;
    private double _expandedWidth = 420, _expandedHeight = 650;
    private string? _standalonePassword;
    private static readonly IBrush Accent = Brush.Parse("#9DF4CF"), Muted = Brush.Parse("#A5B6BC"), Warn = Brush.Parse("#F5C985");
    public IReadOnlyList<ParsedField> DisplayedFields => _current?.Fields ?? Array.Empty<ParsedField>();
    public string DisplayedCode => CodeDisplay.Text ?? "";
    public bool IsCompact => _settings.CompactMode;

    public MainWindow() : this(SettingsStore.Load()) { }
    public MainWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        using var icon = AssetLoader.Open(new Uri("avares://Mint/Assets/Mint.png"));
        Icon = new WindowIcon(icon);
        Topmost = _settings.AlwaysOnTop;
        SyncSettings();
        foreach (var toggle in new[] { SettingTopmost, SettingMonitor, SettingAutoShow, SettingAutoCopy, SettingCloseToTray, SettingClear, SettingPasswordEvery2FA })
            toggle.IsCheckedChanged += SettingChanged;
        _clock.Tick += (_, _) => UpdateCode();
        _statusTimer.Tick += (_, _) => { _statusTimer.Stop(); ResetStatus(); };
        KeyDown += OnKeyDown;
        Opened += OnOpened;
        Closing += OnClosing;
        if (_settings.CompactMode) ApplyCompact(true);
        UpdatePin();
    }

    private void OnOpened(object? sender, EventArgs args)
    {
        if (_started) return;
        _started = true;
        var screen = Screens.ScreenFromWindow(this);
        if (screen is not null) { MaxHeight = screen.WorkingArea.Height / screen.Scaling - 12; if (!_settings.CompactMode) Height = Math.Min(Height, MaxHeight); }
        _clipboard = new ClipboardService(this) { Enabled = _settings.MonitorClipboard };
        _clipboard.TextReceived += (text, manual) => ParseText(text, !manual);
        _clipboard.StatusChanged += message => SetStatus(message, true);
        _clipboard.Start();
        _native = new MacNative(ToggleVisible, () => CopyCurrentCode());
        if (OperatingSystem.IsMacOS() && !_native.RegisterHotkeys()) HotkeyStatus.Text = "部分全局快捷键已被系统或其他应用占用，请使用菜单栏或界面按钮。";
        _clock.Start();
        UpdateMonitor();
        if (Environment.GetCommandLineArgs().Contains("--demo"))
            ParseText("hello@example.com-MintDemo2026!--JBSWY3DPEHPK3PXP----backup@example.com-区域：US-备用字符ABC");
        else if (_settings.MonitorClipboard) _ = _clipboard.ReadAsync();
    }

    public bool ParseText(string text, bool automatic = false)
    {
        var result = ClipboardParser.Parse(text);
        if (!result.IsRecognized || result.Accounts.Count == 0)
        {
            if (!automatic) SetStatus(result.Error ?? "未识别到有效 2FA", true);
            return false;
        }
        var selected = result.Accounts.FirstOrDefault(a => a.Otp is not null);
        selected ??= result.Accounts.FirstOrDefault(RandomPasswordGenerator.HasEmailAndPassword);
        if (automatic && selected is null) return false;
        _accounts = result.Accounts.Select(a => RandomPasswordGenerator.OnRecognition(a, _settings.GeneratePasswordForEvery2FA)).ToArray();
        int index = selected is null ? 0 : result.Accounts.ToList().IndexOf(selected);
        BatchTab.Content = $"账号 · {_accounts.Count}";
        SelectAccount(_accounts[index]);
        BuildAccounts();
        if (!automatic) InputText.Clear();
        SetStatus(_accounts.Count > 1 ? $"已识别 {_accounts.Count} 个账号" : "已识别");
        if (automatic && _settings.AutoShow) RestoreWindow(false);
        if (automatic && _settings.AutoCopy) CopyCurrentCode();
        return true;
    }

    private void SelectAccount(ParsedAccount account)
    {
        _current = account; _lastSecond = -1;
        UpdateRandomPassword();
        ProfileLabel.Text = account.Account.Length > 0 ? account.Account : account.Otp?.Label is { Length: > 0 } label ? label : "来自剪贴板的 2FA";
        AlgorithmLabel.Text = account.Otp?.Algorithm ?? "OTP";
        CodeType.Text = account.Otp is not null ? "验证码" : "等待密钥";
        MiniSecret.Text = account.Otp is { Secret: var key } ? key.Length > 8 ? $"{key[..4]} … {key[^4..]}" : key : "等待有效 2FA";
        FieldsList.Children.Clear();
        foreach (var field in account.Fields)
        {
            if (FieldsList.Children.Count > 0) FieldsList.Children.Add(new Border { Height = 1, Background = Brush.Parse("#303B41") });
            var row = new Grid { MinHeight = 46, DataContext = field };
            var lines = new StackPanel { Spacing = 1, Margin = new Thickness(0, 6), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            lines.Children.Add(new TextBlock { Text = field.Label, Foreground = Muted, FontSize = 10 });
            var copy = new Button
            {
                Content = new TextBlock { Text = field.Value, FontSize = 13, TextWrapping = TextWrapping.Wrap, LineHeight = 19 },
                Classes = { "copyText" }, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                Margin = new Thickness(-4, 0, -4, 0), Tag = field
            };
            ToolTip.SetTip(copy, "点击复制");
            Avalonia.Automation.AutomationProperties.SetName(copy, $"复制{field.Label}");
            copy.Click += async (_, _) => await CopyValueAsync(field.Value, field.Label);
            lines.Children.Add(copy); row.Children.Add(lines); FieldsList.Children.Add(row);
        }
        FieldCount.Text = $"{account.Fields.Count} 项";
        DetailsPanel.IsVisible = account.Fields.Count > 0;
        WarningText.Text = account.Warning;
        WarningText.IsVisible = account.Warning is not null;
        UpdateCode();
    }
    private void BuildAccounts()
    {
        AccountList.Children.Clear();
        for (int i = 0; i < _accounts.Count; i++)
        {
            var account = _accounts[i];
            var button = new Button { Content = new TextBlock { Text = $"{i + 1:00}  {(account.Account.Length > 0 ? account.Account : "独立 2FA / 验证码")}", TextTrimming = TextTrimming.CharacterEllipsis }, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
            button.Click += (_, _) => { SelectAccount(account); BuildAccounts(); SetStatus("已切换账号"); };
            if (ReferenceEquals(account, _current)) button.Background = Brush.Parse("#294036");
            AccountList.Children.Add(button);
        }
    }
    private static string FormatCode(string code) => code.Insert(code.Length / 2, " ");
    public void UpdateCode(DateTimeOffset? timestamp = null)
    {
        var now = timestamp ?? DateTimeOffset.UtcNow;
        if (_current?.Otp is { } profile)
        {
            double remaining = profile.Period - now.ToUnixTimeMilliseconds() / 1000d % profile.Period;
            TimeProgress.Maximum = MiniProgress.Maximum = profile.Period;
            TimeProgress.Value = MiniProgress.Value = remaining;
            Countdown.Text = MiniCountdown.Text = $"{Math.Ceiling(remaining):00} s";
            TimeProgress.Foreground = MiniProgress.Foreground = remaining <= 5 ? Warn : Accent;
            if (_lastSecond == now.ToUnixTimeSeconds()) return;
            _lastSecond = now.ToUnixTimeSeconds();
            try
            {
                string code = Totp.Generate(profile, now);
                CodeDisplay.Text = MiniCode.Text = FormatCode(code);
                CodeDisplay.FontSize = code.Length == 8 ? 41 : 53;
                MiniCode.FontSize = code.Length == 8 ? 34 : 42;
                NextCodeLabel.Text = "下一组 " + FormatCode(Totp.Generate(profile, now.AddSeconds(Totp.SecondsRemaining(profile, now))));
                CodeDisplayButton.IsEnabled = MiniCodeButton.IsEnabled = true;
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
            { CodeDisplay.Text = MiniCode.Text = "— — —"; CodeDisplayButton.IsEnabled = MiniCodeButton.IsEnabled = false; SetStatus("密钥或系统时间无效", true); }
        }
        else
        {
            CodeDisplay.Text = MiniCode.Text = "— — —";
            CodeDisplayButton.IsEnabled = MiniCodeButton.IsEnabled = false;
            CodeDisplay.FontSize = 53; MiniCode.FontSize = 42;
            NextCodeLabel.Text = "";
            Countdown.Text = MiniCountdown.Text = "-- s";
            TimeProgress.Value = MiniProgress.Value = 0;
        }
    }

    public async void CopyCurrentCode()
    {
        string? code;
        try { code = _current?.Otp is { } profile ? Totp.Generate(profile, DateTimeOffset.UtcNow) : null; }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException) { SetStatus("验证码生成失败", true); return; }
        if (code is null) { SetStatus("请先复制或粘贴 2FA 密钥", true); return; }
        await CopyValueAsync(code, "验证码");
    }
    public async Task<bool> CopyValueAsync(string value, string label)
    {
        bool copied = _clipboard is not null && await _clipboard.CopyAsync(value, _settings.ClearClipboardAfter30Seconds);
        SetStatus(copied ? $"✓ 已复制{label}" : "剪贴板暂时不可用，请重试", !copied);
        return copied;
    }
    private void SetStatus(string message, bool warning = false)
    {
        StatusText.Text = message; StatusText.Foreground = warning ? Warn : Accent;
        MiniHint.Text = message.StartsWith('✓') ? "已复制" : warning ? "!" : "";
        _statusTimer.Stop(); _statusTimer.Start();
    }
    private void ResetStatus()
    {
        StatusText.Text = "";
        StatusText.Foreground = Muted; MiniHint.Text = "";
    }
    public void RestoreWindow(bool activate = true)
    {
        if (_disposed) return;
        ShowActivated = activate;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (activate) Activate();
        KeepOnScreen(); UpdateCode();
    }
    private void ToggleVisible() { if (IsVisible && WindowState != WindowState.Minimized) Hide(); else RestoreWindow(); }
    public void ToggleCompact() { _settings.CompactMode = !_settings.CompactMode; ApplyCompact(_settings.CompactMode); SaveSettings(); }
    public void ApplyCompact(bool compact)
    {
        SettingsPanel.IsVisible = false;
        StandardHeader.IsVisible = MainScroll.IsVisible = StandardFooter.IsVisible = !compact;
        MiniPanel.IsVisible = compact;
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
        if (compact)
        {
            _expandedWidth = Width; _expandedHeight = Height;
            MinWidth = 280; MinHeight = 124; CanResize = false; Width = 304; Height = 136;
        }
        else
        {
            MinWidth = 400; MinHeight = 340; CanResize = true;
            Width = Math.Max(400, _expandedWidth); Height = Math.Min(Math.Max(650, _expandedHeight), MaxHeight);
        }
        if (_started) KeepOnScreen();
    }
    private void KeepOnScreen()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;
        int width = (int)(Width * screen.Scaling), height = (int)(Height * screen.Scaling);
        var area = screen.WorkingArea;
        Position = new PixelPoint(Math.Clamp(Position.X, area.X, Math.Max(area.X, area.Right - width)), Math.Clamp(Position.Y, area.Y, Math.Max(area.Y, area.Bottom - height)));
    }
    private void UpdatePin() { PinButton.Foreground = MiniPin.Foreground = Topmost ? Accent : Muted; }
    private void UpdateMonitor()
    {
        if (_clipboard is not null) _clipboard.Enabled = _settings.MonitorClipboard;
        MonitorDot.Fill = _settings.MonitorClipboard ? Accent : Warn;
        MonitorLabel.Text = _settings.MonitorClipboard ? "监听中" : "已暂停";
        MonitorButton.Content = _settings.MonitorClipboard ? "暂停" : "继续";
    }
    private void SyncSettings()
    {
        _syncing = true;
        SettingTopmost.IsChecked = _settings.AlwaysOnTop; SettingMonitor.IsChecked = _settings.MonitorClipboard;
        SettingAutoShow.IsChecked = _settings.AutoShow; SettingAutoCopy.IsChecked = _settings.AutoCopy;
        SettingCloseToTray.IsChecked = _settings.CloseToTray; SettingClear.IsChecked = _settings.ClearClipboardAfter30Seconds;
        SettingPasswordEvery2FA.IsChecked = _settings.GeneratePasswordForEvery2FA;
        _syncing = false;
    }
    private void SettingChanged(object? sender, RoutedEventArgs args)
    {
        if (_syncing) return;
        _settings.AlwaysOnTop = SettingTopmost.IsChecked == true; _settings.MonitorClipboard = SettingMonitor.IsChecked == true;
        _settings.AutoShow = SettingAutoShow.IsChecked == true; _settings.AutoCopy = SettingAutoCopy.IsChecked == true;
        _settings.CloseToTray = SettingCloseToTray.IsChecked == true; _settings.ClearClipboardAfter30Seconds = SettingClear.IsChecked == true;
        _settings.GeneratePasswordForEvery2FA = SettingPasswordEvery2FA.IsChecked == true;
        Topmost = _settings.AlwaysOnTop; UpdatePin(); UpdateMonitor(); SaveSettings();
    }
    private void SaveSettings() { if (!SettingsStore.Save(_settings)) SetStatus("偏好本次生效，但未能保存", true); }
    private void OnClosing(object? sender, WindowClosingEventArgs args)
    {
        if (!_disposed && _settings.CloseToTray && args.CloseReason == WindowCloseReason.WindowClosing) { args.Cancel = true; Hide(); }
    }
    public void DisposeServices()
    {
        if (_disposed) return;
        _disposed = true; _clock.Stop(); _statusTimer.Stop(); _clipboard?.Dispose(); _native?.Dispose();
        _current = null; _accounts = Array.Empty<ParsedAccount>(); FieldsList.Children.Clear(); AccountList.Children.Clear(); InputText.Clear();
    }
    private void OnKeyDown(object? sender, KeyEventArgs args)
    {
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (args.Key == Key.Enter && args.KeyModifiers.HasFlag(modifier)) { ParseText(InputText.Text ?? ""); args.Handled = true; }
        if (args.Key == Key.Escape) SettingsPanel.IsVisible = false;
    }
    private void Header_PointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (args.Source is not Control source || !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        for (Control? cursor = source; cursor is not null; cursor = cursor.Parent as Control) if (cursor is Button) return;
        BeginMoveDrag(args);
    }
    private void Compact_Click(object? sender, RoutedEventArgs args) => ToggleCompact();
    private void Pin_Click(object? sender, RoutedEventArgs args) { Topmost = !Topmost; _settings.AlwaysOnTop = Topmost; SyncSettings(); UpdatePin(); SaveSettings(); }
    private void Settings_Click(object? sender, RoutedEventArgs args) => SettingsPanel.IsVisible = !SettingsPanel.IsVisible;
    private void Minimize_Click(object? sender, RoutedEventArgs args) => WindowState = WindowState.Minimized;
    private void Close_Click(object? sender, RoutedEventArgs args) => Close();
    private void Exit_Click(object? sender, RoutedEventArgs args) { if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown(); }
    private void Monitor_Click(object? sender, RoutedEventArgs args) { _settings.MonitorClipboard = !_settings.MonitorClipboard; SyncSettings(); UpdateMonitor(); SaveSettings(); ResetStatus(); }
    private void Live_Click(object? sender, RoutedEventArgs args) => BatchPanel.IsVisible = false;
    private void Batch_Click(object? sender, RoutedEventArgs args) => BatchPanel.IsVisible = true;
    private void Parse_Click(object? sender, RoutedEventArgs args) => ParseText(InputText.Text ?? "");
    private async void Read_Click(object? sender, RoutedEventArgs args) { if (_clipboard is not null) await _clipboard.ReadAsync(); }
    private void CopyCode_Click(object? sender, RoutedEventArgs args) => CopyCurrentCode();
    private void UpdateRandomPassword()
    {
        string? value = _current?.GeneratedPassword ?? (_current is null ? _standalonePassword : null);
        RandomPasswordValue.Text = value ?? "—";
        RandomPasswordValue.FontSize = 19;
        RandomPasswordDisplayButton.IsEnabled = value is not null;
    }
    private void RegeneratePassword_Click(object? sender, RoutedEventArgs args)
    {
        string value = RandomPasswordGenerator.Generate();
        if (_current is not null)
        {
            var accounts = _accounts.ToArray(); int index = Array.IndexOf(accounts, _current);
            _current = _current with { GeneratedPassword = value };
            if (index >= 0) accounts[index] = _current;
            _accounts = accounts; BuildAccounts();
        }
        else _standalonePassword = value;
        UpdateRandomPassword(); SetStatus($"已生成新的 {value.Length} 位随机密码");
    }
    private async void CopyRandomPassword_Click(object? sender, RoutedEventArgs args)
    {
        string? value = _current?.GeneratedPassword ?? (_current is null ? _standalonePassword : null);
        if (value is not null) await CopyValueAsync(value, "随机密码");
    }
    public void ClearSession()
    {
        _accounts = Array.Empty<ParsedAccount>(); _current = null; _lastSecond = -1;
        _standalonePassword = null; UpdateRandomPassword();
        FieldsList.Children.Clear(); AccountList.Children.Clear(); InputText.Clear(); BatchTab.Content = "账号 · 0";
        MiniSecret.Text = "等待 2FA 密钥"; ProfileLabel.Text = "等待密钥"; FieldCount.Text = "";
        WarningText.IsVisible = DetailsPanel.IsVisible = false; UpdateCode(); SetStatus("已清空");
    }
    private void Clear_Click(object? sender, RoutedEventArgs args) => ClearSession();
}
