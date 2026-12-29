using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MintOtp.Core;
using MintOtp.Services;

namespace MintOtp;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly HistoryVault? _history;
    private readonly RecentAccounts _recent = new();
    private HistoryPanel? _historyPanel;
    private bool _returnToSettings, _fromVault, _miniOpen;
    private double _accountWidth, _accountHeight, _accountMinWidth, _accountMinHeight;
    private double _accountLeft, _accountTop;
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
    private readonly DispatcherTimer _clock;
    private readonly DispatcherTimer _statusTimer;
    private ClipboardMonitor? _clipboard;
    private NativeWindowService? _native;
    private IReadOnlyList<ParsedAccount> _accounts = Array.Empty<ParsedAccount>();
    private ParsedAccount? _current;
    private bool _exiting;
    private bool _batchOpen;
    private bool _loaded;
    private long _lastSecond = -1;
    private double _expandedHeight = 650;
    private double _expandedWidth = 420;
    private string? _standalonePassword;
    private string? _currentFingerprint;
    private int _copyRequest;

    public MainWindow() : this(SettingsStore.Load(), HistoryStorage.ForCurrentUser()) { }

    public MainWindow(AppSettings settings) : this(settings, null) { }

    public MainWindow(AppSettings settings, HistoryVault? history)
    {
        InitializeComponent();
        _updates = new UpdateController(new UpdateService(), (status, canCheck, canDownload) =>
        {
            UpdateStatusText.Text = status;
            if (canCheck && canDownload && SettingsOverlay.Visibility != Visibility.Visible)
                SetStatus(status);
            CheckUpdateButton.IsEnabled = canCheck;
            DownloadUpdateButton.IsEnabled = canDownload;
            DownloadUpdateButton.Content = _updates?.CanInstall == true ? "安装并重启" : "下载更新";
            LaterUpdateButton.Visibility = _updates?.CanDefer == true ? Visibility.Visible : Visibility.Collapsed;
        });
        _settings = settings;
        _history = history;
        RefreshAccountTabs();
        _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _clock.Tick += (_, _) =>
        {
            if (_fromVault && _history?.IsUnlocked != true) ClearRestoredAccount();
            UpdateCode();
        };
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _statusTimer.Tick += (_, _) => { _statusTimer.Stop(); ResetStatus(); };
        SyncSettings();
        Topmost = _settings.AlwaysOnTop;
        UpdatePin();
        MaxHeight = Math.Max(340, SystemParameters.WorkArea.Height - 12);
        Height = Math.Min(650, MaxHeight);
        _expandedHeight = Height;
        if (_settings.CompactMode) ApplyCompact(true);
        SourceInitialized += (_, _) =>
        {
            AppLog.StartupStep("clipboard.initialize");
            _clipboard = new ClipboardMonitor(this) { Enabled = _settings.MonitorClipboard };
            _clipboard.TextReceived += (_, args) => ParseInput(args.Text, !args.IsManual);
            _clipboard.StatusChanged += (_, status) => SetStatus(status);
            AppLog.StartupStep("hotkeys.register");
            _native = new NativeWindowService(this, CopyCurrentCode, RestoreWindow);
            if (!_native.RegisterHotkeys()) HotkeyStatus.Text = "部分全局快捷键被其他程序占用，可使用界面按钮。";
            AppLog.StartupStep("tray.create");
            _native.CreateTray(ExitApplication);
            AppLog.StartupStep("window.load");
        };
        AppLog.Write("window.created", new { compact = _settings.CompactMode, topmost = _settings.AlwaysOnTop });
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        _clock.Start();
        UpdateMonitorState();
        if (Environment.GetCommandLineArgs().Contains("--demo", StringComparer.OrdinalIgnoreCase))
            ParseInput("hello@example.com-MintDemo2026!--JBSWY3DPEHPK3PXP----backup@example.com-区域：US-备用字符ABC", false);
        else if (_settings.MonitorClipboard) _clipboard?.ReadNow();
        AppLog.Ready();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(UpdateInstaller.SignalReady));
        RefreshLogStatus();
        if (!AppLog.CanWrite) SetStatus(AppLog.StorageStatus, true);
        if (UpdateInstaller.Recovered)
        {
            UpdateStatusText.Text = "更新失败，已恢复旧版。";
            SetStatus("更新失败，已恢复旧版。", true);
        }
        else if (!AppLog.IsTestMode) _ = _updates.CheckAsync();
    }

    private void ParseInput(string text, bool automatic)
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
            if (!automatic) SetStatus(result.Error ?? "未识别到内容，请粘贴 2FA 密钥或账号串。", true);
            return;
        }
        var preferred = result.Accounts.FirstOrDefault(a => a.Otp is not null);
        preferred ??= result.Accounts.FirstOrDefault(a => a.HasEmailAndPassword);
        if (automatic && preferred is null)
        {
            AppLog.Write("input.ignored", new { reason = "no-2fa-or-email-password", automatic, fingerprint });
            return;
        }
        _fromVault = false;
        _accounts = result.Accounts.Select(RandomPasswordGenerator.OnRecognition).ToArray();
        UpdateMiniCredentials();
        bool historySaved = HistoryStorage.Capture(_history, _recent, _accounts, automatic);
        _recognitionRevision++;
        _unsavedBatch = !historySaved;
        _historyPanel?.OnCaptured();
        int selectedIndex = preferred is null ? 0 : result.Accounts.ToList().IndexOf(preferred);
        _currentFingerprint = fingerprint;
        AppLog.Write("input.displayed", new
        {
            accounts = _accounts.Count, selectedIndex,
            generatedPasswords = _accounts.Count(account => account.GeneratedPassword is not null), fingerprint
        });
        RefreshAccountTabs();
        SelectAccount(_accounts[selectedIndex]);
        BuildAccountList();
        if (!automatic) InputText.Clear();
        SetStatus(result.Error ?? (_accounts.Count == 1 ? "已识别" : $"已识别 {_accounts.Count} 个账号"), result.Error is not null);
        if (!historySaved) SetStatus("已识别，写入加密历史失败", true);
        if (automatic && _settings.AutoShow && _historyPanel is null)
        {
            RestoreWindow(activate: false);
        }
        if (automatic && _settings.AutoCopy && GetCurrentCode() is { Length: > 0 } code)
            CopyValue(code, "验证码（自动）");
    }

    private void SelectAccount(ParsedAccount account)
    {
        _current = account;
        AppLog.Write("account.selected", new
        {
            fingerprint = _currentFingerprint, accountIndex = _accounts.ToList().IndexOf(account), hasOtp = account.Otp is not null,
            digits = account.Otp?.Digits, period = account.Otp?.Period, warningPresent = account.Warning is not null,
            fields = account.Fields.Select(field => new { kind = AppLog.FieldKind(field.Label), length = field.Value.Length }).ToArray(),
            hasGeneratedPassword = account.GeneratedPassword is not null
        });
        _lastSecond = -1;
        UpdateRandomPassword();
        MiniSecretLabel.Text = account.Otp is { } otp ? AbbreviateSecret(otp.Secret) : "等待有效 2FA";
        ProfileLabel.Text = account.Account.Length > 0 ? account.Account : account.Otp?.Label is { Length: > 0 } label ? label : "来自剪贴板的 2FA";
        AlgorithmLabel.Text = account.Otp?.Algorithm ?? "—";
        CodeTypeLabel.Text = account.Otp is not null ? "验证码" : "等待密钥";
        FieldsList.Children.Clear();
        for (int i = 0; i < account.Fields.Count; i++)
        {
            ParsedField field = account.Fields[i];
            if (i > 0) FieldsList.Children.Add(new Border { Height = 1, Background = (Brush)FindResource("Line") });
            var row = new Grid { MinHeight = 42, DataContext = field };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            lines.Children.Add(new TextBlock { Text = field.Label, FontSize = 10, Foreground = (Brush)FindResource("Muted") });
            var value = new TextBlock
            {
                Text = field.Value, FontSize = 13, TextWrapping = TextWrapping.Wrap,
                LineHeight = 18
            };
            var copy = new Button
            {
                Style = (Style)FindResource("CopyTextButton"), Content = value, ToolTip = "点击复制",
                Tag = field, HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(-4, 1, -4, 0)
            };
            System.Windows.Automation.AutomationProperties.SetName(copy, $"复制{field.Label}");
            copy.Click += CopyField_Click;
            lines.Children.Add(copy);
            lines.Margin = new Thickness(0, 4, 0, 4);
            row.Children.Add(lines);
            FieldsList.Children.Add(row);
        }
        FieldCountLabel.Text = $"{account.Fields.Count} 项";
        DetailsPanel.Visibility = account.Fields.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        WarningText.Text = account.Warning ?? "";
        WarningText.Visibility = account.Warning is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateCode();
    }

    private void BuildAccountList()
    {
        AccountList.Children.Clear();
        for (int i = 0; i < _accounts.Count; i++)
        {
            ParsedAccount account = _accounts[i];
            var button = new Button
            {
                Content = $"{i + 1:00}   {(account.Account.Length > 0 ? account.Account : account.Otp?.Label is { Length: > 0 } label ? label : "独立 2FA / 验证码")}",
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 2, 0, 2),
                Padding = new Thickness(10, 8, 10, 8),
                Background = ReferenceEquals(account, _current) ? new SolidColorBrush(Color.FromRgb(42, 64, 53)) : Brushes.Transparent,
                BorderThickness = new Thickness(0),
                ToolTip = "切换到此账号"
            };
            // Text trimming bounds unusually long usernames within the list.
            button.Content = new TextBlock { Text = (string)button.Content, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 310, FontSize = 12 };
            button.Click += (_, _) => { SelectAccount(account); BuildAccountList(); SetStatus("已切换账号"); };
            AccountList.Children.Add(button);
        }
    }

    private void UpdateCode()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_current?.Otp is { } profile)
        {
            double seconds = profile.Period - now.ToUnixTimeMilliseconds() / 1000d % profile.Period;
            TimeProgress.Maximum = profile.Period;
            TimeProgress.Value = seconds;
            CountdownLabel.Text = $"{Math.Ceiling(seconds):00} s";
            TimeProgress.Foreground = (Brush)FindResource(seconds <= 5 ? "Warn" : "Accent");
            MiniTimeProgress.Maximum = profile.Period;
            MiniTimeProgress.Value = seconds;
            MiniTimeProgress.Foreground = TimeProgress.Foreground;
            MiniCountdownLabel.Text = CountdownLabel.Text;
            if (_lastSecond == now.ToUnixTimeSeconds()) return;
            _lastSecond = now.ToUnixTimeSeconds();
            try
            {
                string code = Totp.Generate(profile, now);
                CodeDisplay.Text = FormatCode(code);
                CodeDisplay.FontSize = code.Length == 8 ? 43 : 55;
                NextCodeLabel.Text = $"下一组 {FormatCode(Totp.Generate(profile, now.AddSeconds(Totp.SecondsRemaining(profile, now))))}";
                CodeDisplayButton.IsEnabled = true;
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
            {
                AppLog.Write("otp.generation_failed", error: ex);
                CodeDisplay.Text = "— — —";
                CodeDisplayButton.IsEnabled = false;
                SetStatus("无法生成验证码，请检查密钥和系统时间。", true);
            }
        }
        else
        {
            CodeDisplay.Text = "— — —";
            CodeDisplay.FontSize = 55;
            CodeDisplayButton.IsEnabled = false;
            NextCodeLabel.Text = "";
            CountdownLabel.Text = "-- s";
            TimeProgress.Value = 0;
            MiniTimeProgress.Value = 0;
            MiniCountdownLabel.Text = "-- s";
        }
        MiniCodeDisplay.Text = CodeDisplay.Text;
        MiniCodeDisplay.FontSize = _current?.Otp?.Digits == 8 ? 35 : 43;
        MiniCopyButton.IsEnabled = CodeDisplayButton.IsEnabled;
    }

    private string? GetCurrentCode()
    {
        if (_current?.Otp is not { } profile) return null;
        try { return Totp.Generate(profile, DateTimeOffset.UtcNow); }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException) { SetStatus("验证码生成失败，请检查密钥。", true); return null; }
    }
    private static string FormatCode(string code) => code.Insert(code.Length / 2, " ");
    private static string AbbreviateSecret(string secret) => secret.Length > 8 ? $"{secret[..4]} … {secret[^4..]}" : $"{secret[..Math.Min(2, secret.Length)]} …";
    private void CopyCurrentCode() { if (GetCurrentCode() is { Length: > 0 } code) CopyValue(code, "验证码", true); else SetStatus("先复制或粘贴一个 2FA 密钥。", true); }
    private async void CopyValue(string? value, string name, bool refreshCode = false)
    {
        if (string.IsNullOrEmpty(value)) return;
        int request = ++_copyRequest;
        if (_clipboard is null) return;
        AppLog.Write("clipboard.copy_requested", new { request, kind = AppLog.FieldKind(name), fingerprint = _currentFingerprint });
        // A clipboard lock can straddle a TOTP boundary; compute again on retries.
        TotpProfile? profile = refreshCode ? _current?.Otp : null;
        var result = profile is null
            ? await _clipboard.CopyAsync(value, _settings.ClearClipboardAfter30Seconds)
            : await _clipboard.CopyAsync(() => Totp.Generate(profile, DateTimeOffset.UtcNow), _settings.ClearClipboardAfter30Seconds);
        AppLog.Write("clipboard.copy_completed", new { request, kind = AppLog.FieldKind(name), outcome = result.ToString(), clearAfter = _settings.ClearClipboardAfter30Seconds });
        if (request != _copyRequest || _exiting) return;
        if (result == ClipboardCopyResult.Success)
            SetStatus($"✓ 已复制{name}" + (_settings.ClearClipboardAfter30Seconds ? " · 30 秒后清理" : ""));
        else if (result == ClipboardCopyResult.Failed) SetStatus("剪贴板持续被其他程序占用，自动重试未成功。", true);
    }
    private void SetStatus(string text, bool warning = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = (Brush)FindResource(warning ? "Warn" : "Accent");
        MiniHint.Text = text.StartsWith("✓", StringComparison.Ordinal) ? "已复制" : warning ? "!" : "";
        _statusTimer.Stop(); _statusTimer.Start();
    }
    private void ResetStatus()
    {
        StatusText.Foreground = (Brush)FindResource("Muted");
        StatusText.Text = "";
        MiniHint.Text = "";
    }
    private void SyncSettings()
    {
        SettingMiniAccount.IsChecked = _settings.MiniAccountEnabled;
        SettingTopmost.IsChecked = _settings.AlwaysOnTop;
        SettingMonitor.IsChecked = _settings.MonitorClipboard;
        SettingAutoShow.IsChecked = _settings.AutoShow;
        SettingAutoCopy.IsChecked = _settings.AutoCopy;
        SettingClear.IsChecked = _settings.ClearClipboardAfter30Seconds;
        SettingTray.IsChecked = _settings.CloseToTray;
    }
    private void SaveSettings()
    {
        if (!AppLog.IsTestMode && !SettingsStore.Save(_settings)) SetStatus("偏好暂时无法保存，本次使用仍然生效。", true);
    }
    private void UpdatePin()
    {
        PinButton.Foreground = (Brush)FindResource(Topmost ? "Accent" : "Muted");
        PinButton.Background = Topmost ? new SolidColorBrush(Color.FromRgb(35, 53, 47)) : Brushes.Transparent;
        PinButton.ToolTip = Topmost ? "已置顶 · 点击取消" : "窗口置顶";
        MiniPinButton.Foreground = PinButton.Foreground;
        MiniPinButton.Background = PinButton.Background;
        MiniPinButton.ToolTip = PinButton.ToolTip;
    }
    private void UpdateMonitorState()
    {
        if (_clipboard is not null) _clipboard.Enabled = _settings.MonitorClipboard;
        AppLog.Write("clipboard.monitor_state", new { enabled = _settings.MonitorClipboard });
        MonitorDot.Fill = (Brush)FindResource(_settings.MonitorClipboard ? "Accent" : "Warn");
        MonitorLabel.Text = _settings.MonitorClipboard ? "监听中" : "已暂停";
        MonitorButton.Content = _settings.MonitorClipboard ? "暂停" : "继续";
    }
    private void ApplyCompact(bool compact)
    {
        if (_historyPanel is not null) CloseAccountPage();
        _settings.CompactMode = compact;
        AppLog.Write("window.mode_changed", new { compact });
        SettingsOverlay.Visibility = Visibility.Collapsed;
        foreach (UIElement element in new UIElement[] { StandardHeader, MainScroll, StandardFooter })
            element.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        MiniPanel.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
        if (compact)
        {
            _expandedHeight = Height;
            _expandedWidth = Width;
            MinWidth = 280; MinHeight = 156;
            Width = 304; Height = 156;
            ResizeMode = ResizeMode.NoResize;
        }
        else
        {
            MinWidth = 400; MinHeight = 340;
            Width = Math.Max(_expandedWidth, 400);
            Height = Math.Min(Math.Max(_expandedHeight, 650), MaxHeight);
            ResizeMode = ResizeMode.CanResize;
        }
        _miniOpen = false;
        UpdateMiniCredentials();
        if (_loaded) KeepOnScreen();
    }
    public void RestoreWindow() => RestoreWindow(activate: true);

    private void RestoreWindow(bool activate)
    {
        if (_exiting) return;
        _historyPanel?.CheckExpiration();
        AppLog.Write("window.restoring", new { activate, visible = IsVisible, state = WindowState.ToString(), compact = _settings.CompactMode });
        // All restore routes (relaunch, tray, shortcut, clipboard) share WPF visibility.
        bool previousShowActivated = ShowActivated;
        try
        {
            ShowActivated = activate;
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            KeepOnScreen();
            UpdateCode();
            if (activate) Activate();
        }
        finally { ShowActivated = previousShowActivated; }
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
        MiniExpand.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
        MiniCredentials.Visibility = _miniOpen ? Visibility.Visible : Visibility.Collapsed;
        MiniExpand.Content = _miniOpen ? "\uE70E" : "\uE70D";
        MiniExpand.IsEnabled = first is not null;
        MiniAccountText.Text = _miniOpen && account.Length == 0 ? "—" : account;
        MiniOriginalPasswordText.Text = _miniOpen && password.Length == 0 ? "—" : password;
        MiniAccountButton.IsEnabled = account.Length > 0;
        MiniOriginalPasswordButton.IsEnabled = password.Length > 0;
        if (!_settings.CompactMode || MiniPanel.Visibility != Visibility.Visible) return;
        Height = _miniOpen ? 242 : 156;
        if (_loaded) KeepOnScreen();
    }

    private void MiniExpand_Click(object sender, RoutedEventArgs e)
    {
        if (!_settings.MiniAccountEnabled || !_settings.CompactMode) return;
        _miniOpen = !_miniOpen;
        UpdateMiniCredentials();
    }

    private void MiniField_Click(object sender, RoutedEventArgs e)
    {
        if (!_miniOpen || !_settings.MiniAccountEnabled || FirstLogin is not { } account) return;
        bool password = ReferenceEquals(sender, MiniOriginalPasswordButton);
        string value = password ? account.Password : account.Account;
        if (value.Length > 0) CopyValue(value, password ? "密码" : "账号");
    }

    private void KeepOnScreen()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is null) return;
        var area = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
        var bounds = Rect.Transform(new Rect(area.X, area.Y, area.Width, area.Height), source.CompositionTarget.TransformFromDevice);
        Left = Math.Clamp(Left, bounds.Left, Math.Max(bounds.Left, bounds.Right - ActualWidth));
        Top = Math.Clamp(Top, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - ActualHeight));
    }
    private void ExitApplication() { _exiting = true; Close(); }
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        AppLog.Write("window.close_requested", new { exiting = _exiting, closeToTray = _settings.CloseToTray });
        if (!_exiting && _settings.CloseToTray) { e.Cancel = true; Hide(); return; }
        AppLog.Write("window.closing", new { exiting = _exiting });
        _clock.Stop(); _statusTimer.Stop();
        _clipboard?.Dispose(); _native?.Dispose();
        _historyPanel?.DisposePanel();
        _recent.Clear();
        _accounts = Array.Empty<ParsedAccount>(); _current = null; _currentFingerprint = null; _standalonePassword = null; InputText.Clear();
    }
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source)
        {
            for (DependencyObject? cursor = source; cursor is not null; cursor = VisualTreeHelper.GetParent(cursor))
                if (cursor is Button) return;
        }
        if (e.LeftButton == MouseButtonState.Pressed && e.ClickCount == 1) DragMove();
    }
    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (_historyPanel is not null)
        {
            if (e.Key == Key.Escape) { CloseAccountPage(); e.Handled = true; }
            return;
        }
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { ParseInput(InputText.Text, false); e.Handled = true; }
        if (e.Key == Key.Escape) { SettingsOverlay.Visibility = Visibility.Collapsed; Keyboard.ClearFocus(); }
    }
    private void Pin_Click(object sender, RoutedEventArgs e) { Topmost = !Topmost; _settings.AlwaysOnTop = Topmost; SyncSettings(); UpdatePin(); SaveSettings(); SetStatus(Topmost ? "窗口已置顶" : "已取消置顶"); }
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        SettingsOverlay.Visibility = SettingsOverlay.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        AppLog.Write("settings.panel_toggled", new { visible = SettingsOverlay.Visibility == Visibility.Visible });
        RefreshLogStatus();
    }
    private void RefreshLogStatus()
    {
        LogStatusText.Text = AppLog.StorageStatus;
        LogStatusText.ToolTip = AppLog.DirectoryPath;
    }
    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        bool opened = AppLog.OpenDirectory();
        RefreshLogStatus();
        if (!opened) SetStatus(AppLog.CanWrite ? "无法打开文件夹，请查看日志路径。" : AppLog.StorageStatus, true);
    }
    private void RefreshAccountTabs()
    {
        RecentTab.Content = _history?.IsConfigured == true ? "账号 · 最近" : $"账号 · {_recent.Items.Length}";
        BatchTab.Content = $"本批 · {_accounts.Count}";
        BatchTab.Visibility = _accounts.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (_accounts.Count < 2) { _batchOpen = false; UpdateTabs(); }
    }

    private void RestoreRecord(ParsedAccount account)
    {
        SettingsOverlay.Visibility = Visibility.Collapsed;
        _returnToSettings = false;
        _fromVault = _history?.IsConfigured == true;
        _accounts = new[] { account };
        UpdateMiniCredentials();
        _currentFingerprint = AppLog.Fingerprint(account.SourceText);
        RefreshAccountTabs();
        SelectAccount(account);
        BuildAccountList();
        MainScroll.ScrollToTop();
        SetStatus("已打开账号");
    }

    private void Recent_Click(object sender, RoutedEventArgs e) => OpenHistory(true);
    private void OpenHistory_Click(object sender, RoutedEventArgs e) => OpenHistory(false);
    private void OpenHistory(bool recentOnly)
    {
        if (_history is null || _historyPanel is not null || _settings.CompactMode) return;
        _returnToSettings = !recentOnly && SettingsOverlay.Visibility == Visibility.Visible;
        _accountWidth = Width;
        _accountHeight = Height;
        _accountMinWidth = MinWidth;
        _accountMinHeight = MinHeight;
        _accountLeft = Left; _accountTop = Top;
        if (WindowState == WindowState.Normal)
        {
            MinWidth = 680; MinHeight = Math.Min(430, MaxHeight);
            Width = Math.Max(820, _accountWidth);
            Height = Math.Min(MaxHeight, Math.Max(560, _accountHeight));
            Left = _accountLeft - (Width - _accountWidth) / 2;
            KeepOnScreen();
        }
        SettingsOverlay.Visibility = Visibility.Collapsed;
        _historyPanel = new HistoryPanel(_history, async value => _clipboard is not null &&
            await _clipboard.CopyAsync(value, _settings.ClearClipboardAfter30Seconds) == ClipboardCopyResult.Success,
            _recent, recentOnly, RestoreRecord, CloseAccountPage, ClearRestoredAccount);
        AccountHost.Content = _historyPanel;
        AccountPage.Visibility = Visibility.Visible;
        StandardHeader.Visibility = MainScroll.Visibility = StandardFooter.Visibility = Visibility.Collapsed;
    }

    private void AccountBack_Click(object sender, RoutedEventArgs e) => CloseAccountPage();

    private void CloseAccountPage()
    {
        if (_historyPanel is not { } page) return;
        _historyPanel = null;
        page.DisposePanel();
        AccountHost.Content = null;
        AccountPage.Visibility = Visibility.Collapsed;
        StandardHeader.Visibility = MainScroll.Visibility = StandardFooter.Visibility = Visibility.Visible;
        SettingsOverlay.Visibility = _returnToSettings ? Visibility.Visible : Visibility.Collapsed;
        MinWidth = _accountMinWidth; MinHeight = _accountMinHeight;
        if (WindowState == WindowState.Normal)
        {
            Width = _accountWidth; Height = _accountHeight;
            Left = _accountLeft; Top = _accountTop;
            KeepOnScreen();
        }
        RefreshAccountTabs();
    }

    private void ClearRestoredAccount()
    {
        if (_fromVault) Clear_Click(this, new RoutedEventArgs());
        RefreshAccountTabs();
    }
    private async void CheckUpdate_Click(object sender, RoutedEventArgs e) => await _updates.CheckAsync(manual: true);
    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updates.CanInstall) await _updates.InstallAsync(RestartWarning, () => _recognitionRevision, ExitApplication);
        else await _updates.DownloadAsync();
    }
    private void LaterUpdate_Click(object sender, RoutedEventArgs e) => _updates.RemindLater();
    private void Setting_Changed(object sender, RoutedEventArgs e)
    {
        _settings.MiniAccountEnabled = SettingMiniAccount.IsChecked == true;
        _settings.AlwaysOnTop = SettingTopmost.IsChecked == true;
        _settings.MonitorClipboard = SettingMonitor.IsChecked == true;
        _settings.AutoShow = SettingAutoShow.IsChecked == true;
        _settings.AutoCopy = SettingAutoCopy.IsChecked == true;
        _settings.ClearClipboardAfter30Seconds = SettingClear.IsChecked == true;
        _settings.CloseToTray = SettingTray.IsChecked == true;
        Topmost = _settings.AlwaysOnTop; UpdatePin(); UpdateMonitorState(); SaveSettings(); SetStatus("偏好已更新");
    }
    private void Monitor_Click(object sender, RoutedEventArgs e) { _settings.MonitorClipboard = !_settings.MonitorClipboard; UpdateMonitorState(); SyncSettings(); SaveSettings(); ResetStatus(); }
    private void Compact_Click(object sender, RoutedEventArgs e) { _settings.CompactMode = !_settings.CompactMode; ApplyCompact(_settings.CompactMode); SaveSettings(); }
    private void Minimize_Click(object sender, RoutedEventArgs e) { WindowState = WindowState.Minimized; }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Exit_Click(object sender, RoutedEventArgs e) => ExitApplication();
    private void Parse_Click(object sender, RoutedEventArgs e) => ParseInput(InputText.Text, false);
    private void ReadClipboard_Click(object sender, RoutedEventArgs e) => _clipboard?.ReadNow();
    private void CopyCode_Click(object sender, RoutedEventArgs e) => CopyCurrentCode();
    private void UpdateRandomPassword()
    {
        string? password = _current?.GeneratedPassword ?? (_current is null ? _standalonePassword : null);
        RandomPasswordValue.Text = MiniPasswordValue.Text = password ?? "—";
        RandomPasswordDisplayButton.IsEnabled = MiniPasswordButton.IsEnabled = password is not null;
    }
    private void RegeneratePassword_Click(object sender, RoutedEventArgs e)
    {
        string password = RandomPasswordGenerator.Generate();
        AppLog.Write("password.regenerated", new { length = password.Length, standalone = _current is null });
        if (_current is not null)
        {
            var accounts = _accounts.ToArray();
            int index = Array.IndexOf(accounts, _current);
            _current = _current with { GeneratedPassword = password };
            if (index >= 0) accounts[index] = _current;
            _accounts = accounts;
            BuildAccountList();
        }
        else _standalonePassword = password;
        UpdateRandomPassword();
        SetStatus($"已生成新的 {password.Length} 位随机密码");
    }
    private void CopyRandomPassword_Click(object sender, RoutedEventArgs e) =>
        CopyValue(_current?.GeneratedPassword ?? (_current is null ? _standalonePassword : null), "随机密码");
    private void CopyField_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ParsedField field }) CopyValue(field.Value, field.Label);
    }
    private void InputText_TextChanged(object sender, TextChangedEventArgs e) { if (InputHint is not null) InputHint.Text = InputText.Text.Length == 0 ? "" : $"{InputText.Text.Length:N0} 字符"; }
    private void LiveTab_Click(object sender, RoutedEventArgs e) { _batchOpen = false; UpdateTabs(); }
    private void BatchTab_Click(object sender, RoutedEventArgs e) { _batchOpen = true; UpdateTabs(); }
    private void UpdateTabs()
    {
        BatchPanel.Visibility = _batchOpen ? Visibility.Visible : Visibility.Collapsed;
        LiveTab.Background = _batchOpen ? Brushes.Transparent : new SolidColorBrush(Color.FromRgb(35, 53, 47));
        BatchTab.Background = _batchOpen ? new SolidColorBrush(Color.FromRgb(35, 53, 47)) : Brushes.Transparent;
        LiveTab.Foreground = (Brush)FindResource(_batchOpen ? "Muted" : "Accent");
        BatchTab.Foreground = (Brush)FindResource(_batchOpen ? "Accent" : "Muted");
    }
    private void Clear_Click(object sender, RoutedEventArgs e)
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
        AccountList.Children.Clear(); FieldsList.Children.Clear(); InputText.Clear();
        RefreshAccountTabs(); ProfileLabel.Text = "等待密钥"; CodeTypeLabel.Text = "验证码"; AlgorithmLabel.Text = "TOTP";
        MiniSecretLabel.Text = "等待 2FA 密钥";
        WarningText.Visibility = Visibility.Collapsed; DetailsPanel.Visibility = Visibility.Collapsed;
        FieldCountLabel.Text = ""; UpdateCode(); SetStatus("已清空");
    }
}
