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
    private readonly HistoryVault? _history;
    private readonly RecentAccounts _recent = new();
    private HistoryPanel? _historyPanel;
    private bool _returnToSettings, _fromVault, _miniOpen;
    private double _accountWidth, _accountHeight, _accountMinWidth, _accountMinHeight;
    private PixelPoint _accountPosition;
    private readonly UpdateController _updates;
    private bool _unsavedBatch;
    private int _recognitionRevision;

    private string? RestartWarning()
    {
        if (_recent.Items.Length > 0) return $"有 {_recent.Items.Length} 条最近账号仅在内存中，重启后会清空";
        if (_unsavedBatch || !string.IsNullOrWhiteSpace(InputText.Text)) return "有未保存的资料，重启后会清空";
        if (_accounts.Count > 0 || _standalonePassword is not null) return "重启会清空当前界面的验证码和临时随机密码";
        return null;
    }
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
    private string? _currentFingerprint;
    private static readonly IBrush Accent = Brush.Parse("#9DF4CF"), Muted = Brush.Parse("#A5B6BC"), Warn = Brush.Parse("#F5C985");
    public IReadOnlyList<ParsedField> DisplayedFields => _current?.Fields ?? Array.Empty<ParsedField>();
    public string DisplayedCode => CodeDisplay.Text ?? "";
    public bool IsCompact => _settings.CompactMode;

    public MainWindow() : this(SettingsStore.Load(), HistoryStorage.ForCurrentUser()) { }
    public MainWindow(AppSettings settings) : this(settings, null) { }
    public MainWindow(AppSettings settings, HistoryVault? history)
    {
        InitializeComponent();
        _updates = new UpdateController(new UpdateService(), (status, canCheck, canDownload) =>
        {
            UpdateStatusText.Text = status;
            if (canCheck && canDownload && !SettingsPanel.IsVisible)
                SetStatus(status);
            CheckUpdateButton.IsEnabled = canCheck;
            DownloadUpdateButton.IsEnabled = canDownload;
            DownloadUpdateButton.Content = _updates?.CanInstall == true ? "安装并重启" : "下载更新";
            LaterUpdateButton.IsVisible = _updates?.CanDefer == true;
        });
        _settings = settings;
        _history = history;
        RefreshAccountTabs();
        using var icon = AssetLoader.Open(new Uri("avares://Mint/Assets/Mint.png"));
        Icon = new WindowIcon(icon);
        Topmost = _settings.AlwaysOnTop;
        SyncSettings();
        foreach (var toggle in new[] { SettingTopmost, SettingMonitor, SettingAutoShow, SettingAutoCopy, SettingCloseToTray, SettingClear, SettingMiniAccount })
            toggle.IsCheckedChanged += SettingChanged;
        _clock.Tick += (_, _) =>
        {
            if (_fromVault && _history?.IsUnlocked != true) ClearRestoredAccount();
            UpdateCode();
        };
        _statusTimer.Tick += (_, _) => { _statusTimer.Stop(); ResetStatus(); };
        KeyDown += OnKeyDown;
        Opened += OnOpened;
        Closing += OnClosing;
        if (_settings.CompactMode) ApplyCompact(true);
        UpdatePin();
        AppLog.Write("window.created", new { compact = _settings.CompactMode, topmost = _settings.AlwaysOnTop });
    }

    private void OnOpened(object? sender, EventArgs args)
    {
        if (_started) return;
        _started = true;
        var screen = Screens.ScreenFromWindow(this);
        if (screen is not null) { MaxHeight = screen.WorkingArea.Height / screen.Scaling - 12; if (!_settings.CompactMode) Height = Math.Min(Height, MaxHeight); }
        AppLog.StartupStep("clipboard.initialize");
        _clipboard = new ClipboardService(this) { Enabled = _settings.MonitorClipboard };
        _clipboard.TextReceived += (text, manual) => ParseText(text, !manual);
        _clipboard.StatusChanged += message => SetStatus(message, true);
        _clipboard.Start();
        AppLog.StartupStep("hotkeys.register");
        _native = new MacNative(ToggleVisible, () => CopyCurrentCode());
        if (OperatingSystem.IsMacOS() && !_native.RegisterHotkeys()) HotkeyStatus.Text = "部分全局快捷键已被系统或其他应用占用，请使用菜单栏或界面按钮。";
        AppLog.StartupStep("window.load");
        _clock.Start();
        UpdateMonitor();
        if (Environment.GetCommandLineArgs().Contains("--demo"))
            ParseText("hello@example.com-MintDemo2026!--JBSWY3DPEHPK3PXP----backup@example.com-区域：US-备用字符ABC");
        else if (_settings.MonitorClipboard) _ = _clipboard.ReadAsync();
        AppLog.Ready();
        Dispatcher.UIThread.Post(UpdateInstaller.SignalReady, DispatcherPriority.Background);
        RefreshLogStatus();
        if (!AppLog.CanWrite) SetStatus(AppLog.StorageStatus, true);
        if (UpdateInstaller.Recovered)
        {
            UpdateStatusText.Text = "更新失败，已恢复旧版。";
            SetStatus("更新失败，已恢复旧版。", true);
        }
        else if (!AppLog.IsTestMode) _ = _updates.CheckAsync();
    }

    public bool ParseText(string text, bool automatic = false)
    {
        var result = ClipboardParser.Parse(text);
        string? fingerprint = result.IsRecognized && text.Length <= ClipboardParser.MaximumInputBytes ? AppLog.Fingerprint(text) : null;
        AppLog.Write(result.IsRecognized ? "input.parse_completed" : "input.parse_rejected", new
        {
            automatic, characters = text.Length, lines = 1 + text.Count(character => character == '\n'),
            recognized = result.IsRecognized, accounts = result.Accounts.Count,
            accountsWithOtp = result.Accounts.Count(account => account.Otp is not null),
            extractedFields = result.Accounts.Sum(account => account.Fields.Count),
            errorPresent = result.Error is not null, fingerprint,
            separators = text.Count(character => character == '-'), hasMarkup = text.Contains("](", StringComparison.Ordinal)
        });
        if (!result.IsRecognized || result.Accounts.Count == 0)
        {
            if (!automatic) SetStatus(result.Error ?? "未识别到有效 2FA", true);
            return false;
        }
        var selected = result.Accounts.FirstOrDefault(a => a.Otp is not null);
        selected ??= result.Accounts.FirstOrDefault(a => a.HasEmailAndPassword);
        if (automatic && selected is null)
        {
            AppLog.Write("input.ignored", new { reason = "no-2fa-or-email-password", automatic, fingerprint });
            return false;
        }
        _fromVault = false;
        _accounts = result.Accounts.Select(RandomPasswordGenerator.OnRecognition).ToArray();
        UpdateMiniCredentials();
        bool historySaved = HistoryStorage.Capture(_history, _recent, _accounts, automatic);
        _recognitionRevision++;
        _unsavedBatch = !historySaved;
        _historyPanel?.OnCaptured();
        int index = selected is null ? 0 : result.Accounts.ToList().IndexOf(selected);
        _currentFingerprint = fingerprint;
        AppLog.Write("input.displayed", new { accounts = _accounts.Count, selectedIndex = index, generatedPasswords = _accounts.Count(account => account.GeneratedPassword is not null), fingerprint });
        RefreshAccountTabs();
        SelectAccount(_accounts[index]);
        BuildAccounts();
        if (!automatic) InputText.Clear();
        SetStatus(_accounts.Count > 1 ? $"已识别 {_accounts.Count} 个账号" : "已识别");
        if (!historySaved) SetStatus("已识别，写入加密历史失败", true);
        if (automatic && _settings.AutoShow && _historyPanel is null) RestoreWindow(false);
        if (automatic && _settings.AutoCopy) CopyCurrentCode();
        return true;
    }

    private void SelectAccount(ParsedAccount account)
    {
        _current = account; _lastSecond = -1;
        AppLog.Write("account.selected", new
        {
            fingerprint = _currentFingerprint, accountIndex = _accounts.ToList().IndexOf(account), hasOtp = account.Otp is not null,
            digits = account.Otp?.Digits, period = account.Otp?.Period, warningPresent = account.Warning is not null,
            fields = account.Fields.Select(field => new { kind = AppLog.FieldKind(field.Label), length = field.Value.Length }).ToArray(),
            hasGeneratedPassword = account.GeneratedPassword is not null
        });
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
        string kind = AppLog.FieldKind(label);
        string request = Guid.NewGuid().ToString("N");
        AppLog.Write("clipboard.copy_requested", new { kind, request, fingerprint = _currentFingerprint });
        bool copied = _clipboard is not null && await _clipboard.CopyAsync(value, _settings.ClearClipboardAfter30Seconds);
        AppLog.Write("clipboard.copy_completed", new { kind, request, copied, clearAfter = _settings.ClearClipboardAfter30Seconds });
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
        _historyPanel?.CheckExpiration();
        AppLog.Write("window.restoring", new { activate, visible = IsVisible, state = WindowState.ToString(), compact = _settings.CompactMode });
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
        if (_historyPanel is not null) CloseAccountPage();
        _settings.CompactMode = compact;
        AppLog.Write("window.mode_changed", new { compact });
        SettingsPanel.IsVisible = false;
        StandardHeader.IsVisible = MainScroll.IsVisible = StandardFooter.IsVisible = !compact;
        MiniPanel.IsVisible = compact;
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
        if (compact)
        {
            _expandedWidth = Width; _expandedHeight = Height;
            MinWidth = 280; MinHeight = 156; CanResize = false; Width = 304; Height = 156;
        }
        else
        {
            MinWidth = 400; MinHeight = 340; CanResize = true;
            Width = Math.Max(400, _expandedWidth); Height = Math.Min(Math.Max(650, _expandedHeight), MaxHeight);
        }
        _miniOpen = false;
        UpdateMiniCredentials();
        if (_started) KeepOnScreen();
    }
    private ParsedAccount? FirstLogin => _accounts.FirstOrDefault(row =>
        !string.IsNullOrWhiteSpace(row.Account) || !string.IsNullOrEmpty(row.Password));

    private void UpdateMiniCredentials()
    {
        bool allowed = _settings.CompactMode && _settings.MiniAccountEnabled;
        var first = allowed ? FirstLogin : null;
        if (first is null) _miniOpen = false;
        string account = _miniOpen ? first!.Account : "";
        string password = _miniOpen ? first!.Password : "";
        MiniExpand.IsVisible = allowed;
        MiniCredentials.IsVisible = _miniOpen;
        MiniExpand.Content = _miniOpen ? "⌃" : "⌄";
        MiniExpand.IsEnabled = first is not null;
        MiniAccountText.Text = _miniOpen && account.Length == 0 ? "—" : account;
        MiniOriginalPasswordText.Text = _miniOpen && password.Length == 0 ? "—" : password;
        MiniAccountButton.IsEnabled = account.Length > 0;
        MiniOriginalPasswordButton.IsEnabled = password.Length > 0;
        if (!_settings.CompactMode || !MiniPanel.IsVisible) return;
        Height = _miniOpen ? 242 : 156;
        if (_started) KeepOnScreen();
    }

    private void MiniExpand_Click(object? sender, RoutedEventArgs args)
    {
        if (!_settings.MiniAccountEnabled || !_settings.CompactMode) return;
        _miniOpen = !_miniOpen;
        UpdateMiniCredentials();
    }

    private async void MiniField_Click(object? sender, RoutedEventArgs args)
    {
        if (!_miniOpen || !_settings.MiniAccountEnabled || FirstLogin is not { } account) return;
        bool password = ReferenceEquals(sender, MiniOriginalPasswordButton);
        string value = password ? account.Password : account.Account;
        if (value.Length > 0) await CopyValueAsync(value, password ? "密码" : "账号");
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
        AppLog.Write("clipboard.monitor_state", new { enabled = _settings.MonitorClipboard });
        MonitorDot.Fill = _settings.MonitorClipboard ? Accent : Warn;
        MonitorLabel.Text = _settings.MonitorClipboard ? "监听中" : "已暂停";
        MonitorButton.Content = _settings.MonitorClipboard ? "暂停" : "继续";
    }
    private void SyncSettings()
    {
        _syncing = true;
        SettingMiniAccount.IsChecked = _settings.MiniAccountEnabled;
        SettingTopmost.IsChecked = _settings.AlwaysOnTop; SettingMonitor.IsChecked = _settings.MonitorClipboard;
        SettingAutoShow.IsChecked = _settings.AutoShow; SettingAutoCopy.IsChecked = _settings.AutoCopy;
        SettingCloseToTray.IsChecked = _settings.CloseToTray; SettingClear.IsChecked = _settings.ClearClipboardAfter30Seconds;
        _syncing = false;
    }
    private void SettingChanged(object? sender, RoutedEventArgs args)
    {
        if (_syncing) return;
        _settings.MiniAccountEnabled = SettingMiniAccount.IsChecked == true;
        _settings.AlwaysOnTop = SettingTopmost.IsChecked == true; _settings.MonitorClipboard = SettingMonitor.IsChecked == true;
        _settings.AutoShow = SettingAutoShow.IsChecked == true; _settings.AutoCopy = SettingAutoCopy.IsChecked == true;
        _settings.CloseToTray = SettingCloseToTray.IsChecked == true; _settings.ClearClipboardAfter30Seconds = SettingClear.IsChecked == true;
        Topmost = _settings.AlwaysOnTop; UpdatePin(); UpdateMonitor(); SaveSettings();
    }
    private void SaveSettings() { if (!AppLog.IsTestMode && !SettingsStore.Save(_settings)) SetStatus("偏好本次生效，但未能保存", true); }
    private void OnClosing(object? sender, WindowClosingEventArgs args)
    {
        AppLog.Write("window.closing", new { disposed = _disposed, closeToTray = _settings.CloseToTray, reason = args.CloseReason.ToString() });
        if (!_disposed && _settings.CloseToTray && args.CloseReason == WindowCloseReason.WindowClosing) { args.Cancel = true; Hide(); }
    }
    public void DisposeServices()
    {
        if (_disposed) return;
        AppLog.Write("window.services_disposing");
        _disposed = true; _clock.Stop(); _statusTimer.Stop(); _clipboard?.Dispose(); _native?.Dispose();
        _historyPanel?.DisposePanel();
        _recent.Clear();
        _current = null; _currentFingerprint = null; _accounts = Array.Empty<ParsedAccount>(); FieldsList.Children.Clear(); AccountList.Children.Clear(); InputText.Clear();
    }
    private void OnKeyDown(object? sender, KeyEventArgs args)
    {
        if (_historyPanel is not null)
        {
            if (args.Key == Key.Escape) { CloseAccountPage(); args.Handled = true; }
            return;
        }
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
    private void Settings_Click(object? sender, RoutedEventArgs args)
    {
        SettingsPanel.IsVisible = !SettingsPanel.IsVisible;
        AppLog.Write("settings.panel_toggled", new { visible = SettingsPanel.IsVisible });
        RefreshLogStatus();
    }
    private void RefreshLogStatus()
    {
        LogStatusText.Text = AppLog.StorageStatus;
        ToolTip.SetTip(LogStatusText, AppLog.DirectoryPath);
    }
    private void OpenLogs_Click(object? sender, RoutedEventArgs args)
    {
        bool opened = AppLog.OpenDirectory();
        RefreshLogStatus();
        if (!opened) SetStatus(AppLog.CanWrite ? "无法打开文件夹，请查看日志路径。" : AppLog.StorageStatus, true);
    }
    private void RefreshAccountTabs()
    {
        RecentTab.Content = _history?.IsConfigured == true ? "账号 · 最近" : $"账号 · {_recent.Items.Length}";
        BatchTab.Content = $"本批 · {_accounts.Count}";
        BatchTab.IsVisible = _accounts.Count > 1;
        if (_accounts.Count < 2) { BatchPanel.IsVisible = false; }
    }

    private void RestoreRecord(ParsedAccount account)
    {
        SettingsPanel.IsVisible = false;
        _returnToSettings = false;
        _fromVault = _history?.IsConfigured == true;
        _accounts = new[] { account };
        UpdateMiniCredentials();
        _currentFingerprint = AppLog.Fingerprint(account.SourceText);
        RefreshAccountTabs();
        SelectAccount(account);
        BuildAccounts();
        MainScroll.Offset = default;
        SetStatus("已打开账号");
    }

    private void Recent_Click(object? sender, RoutedEventArgs args) => OpenHistory(true);
    private void OpenHistory_Click(object? sender, RoutedEventArgs args) => OpenHistory(false);
    private void OpenHistory(bool recentOnly)
    {
        if (_history is null || _historyPanel is not null || _settings.CompactMode) return;
        _returnToSettings = !recentOnly && SettingsPanel.IsVisible;
        _accountWidth = Width;
        _accountHeight = Height;
        _accountMinWidth = MinWidth;
        _accountMinHeight = MinHeight;
        _accountPosition = Position;
        if (WindowState == WindowState.Normal)
        {
            MinWidth = 680; MinHeight = Math.Min(430, MaxHeight);
            Width = Math.Max(820, _accountWidth);
            Height = Math.Min(MaxHeight, Math.Max(560, _accountHeight));
            Position = new PixelPoint(_accountPosition.X - (int)((Width - _accountWidth) * (Screens.ScreenFromWindow(this)?.Scaling ?? 1) / 2), _accountPosition.Y);
            KeepOnScreen();
        }
        SettingsPanel.IsVisible = false;
        _historyPanel = new HistoryPanel(_history, async value => _clipboard is not null &&
            await _clipboard.CopyAsync(value, _settings.ClearClipboardAfter30Seconds),
            _recent, recentOnly, RestoreRecord, CloseAccountPage, ClearRestoredAccount);
        AccountHost.Content = _historyPanel;
        AccountPage.IsVisible = true;
        StandardHeader.IsVisible = MainScroll.IsVisible = StandardFooter.IsVisible = false;
    }

    private void AccountBack_Click(object? sender, RoutedEventArgs args) => CloseAccountPage();

    private void CloseAccountPage()
    {
        if (_historyPanel is not { } page) return;
        _historyPanel = null;
        page.DisposePanel();
        AccountHost.Content = null;
        AccountPage.IsVisible = false;
        StandardHeader.IsVisible = MainScroll.IsVisible = StandardFooter.IsVisible = true;
        SettingsPanel.IsVisible = _returnToSettings;
        MinWidth = _accountMinWidth; MinHeight = _accountMinHeight;
        if (WindowState == WindowState.Normal)
        {
            Width = _accountWidth; Height = _accountHeight;
            Position = _accountPosition;
            KeepOnScreen();
        }
        RefreshAccountTabs();
    }

    private void ClearRestoredAccount()
    {
        if (_fromVault) ClearSession();
        RefreshAccountTabs();
    }
    private async void CheckUpdate_Click(object? sender, RoutedEventArgs args) => await _updates.CheckAsync(manual: true);
    private async void DownloadUpdate_Click(object? sender, RoutedEventArgs args)
    {
        if (_updates.CanInstall) await _updates.InstallAsync(RestartWarning, () => _recognitionRevision, () => Exit_Click(this, new RoutedEventArgs()));
        else await _updates.DownloadAsync();
    }
    private void LaterUpdate_Click(object? sender, RoutedEventArgs args) => _updates.RemindLater();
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
        RandomPasswordValue.Text = MiniPasswordValue.Text = value ?? "—";
        RandomPasswordDisplayButton.IsEnabled = MiniPasswordButton.IsEnabled = value is not null;
    }
    private void RegeneratePassword_Click(object? sender, RoutedEventArgs args)
    {
        string value = RandomPasswordGenerator.Generate();
        AppLog.Write("password.regenerated", new { length = value.Length, standalone = _current is null });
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
        AppLog.Write("session.cleared", new { accounts = _accounts.Count });
        _recent.Clear();
        _fromVault = false;
        _accounts = Array.Empty<ParsedAccount>(); _current = null; _lastSecond = -1;
        _recognitionRevision++;
        _unsavedBatch = false;
        _miniOpen = false; UpdateMiniCredentials();
        _currentFingerprint = null;
        _standalonePassword = null; UpdateRandomPassword();
        FieldsList.Children.Clear(); AccountList.Children.Clear(); InputText.Clear(); RefreshAccountTabs();
        MiniSecret.Text = "等待 2FA 密钥"; ProfileLabel.Text = "等待密钥"; FieldCount.Text = "";
        WarningText.IsVisible = DetailsPanel.IsVisible = false; UpdateCode(); SetStatus("已清空");
    }
    private void Clear_Click(object? sender, RoutedEventArgs args) => ClearSession();
}
