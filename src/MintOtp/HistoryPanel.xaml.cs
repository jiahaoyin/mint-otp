using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MintOtp.Core;
using MintOtp.Services;

namespace MintOtp;

public partial class HistoryPanel : UserControl
{
    private readonly HistoryVault _vault;
    private readonly Action? _back, _onLocked;
    private readonly RecentAccounts? _recent;
    private readonly bool _recentOnly;
    private readonly Action<ParsedAccount>? _restore;
    private bool _memoryView, _pendingRefresh;
    private readonly Func<string, Task<bool>> _copy;
    private readonly CancellationTokenSource _closing = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private HistoryVault.HistorySession? _session;
    private HistoryRecord[] _records = [];
    private bool _expired;
    private int _unreadable;
    private bool _busy, _changing, _closed, _resetting;
    private readonly DispatcherTimer _codeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly System.Collections.Generic.Dictionary<HistoryRecord, string> _legacyPasswords = new();
    private TotpProfile? _selectedOtp;

    public HistoryPanel(HistoryVault vault, Func<string, Task<bool>> copy, RecentAccounts? recent = null,
        bool recentOnly = false, Action<ParsedAccount>? restore = null, Action? back = null, Action? onLocked = null)
    {
        InitializeComponent();
        _vault = vault;
        _back = back;
        _onLocked = onLocked;
        _recent = recent;
        _recentOnly = recentOnly;
        _restore = restore;

        _copy = copy;
        _codeTimer.Tick += (_, _) => UpdateLiveCode();
        _timer.Tick += (_, _) => CheckExpiration();
        Unloaded += (_, _) => DisposePanel();
        Loaded += (_, _) =>
        {
            if (_closed) return;
            _timer.Start();
            if (_memoryView) SearchInput.Focus();
            else if (_vault.IsConfigured) ResumeSession();
            else PasswordInput.Focus();
        };
        if (recentOnly && !vault.IsConfigured && recent is not null)
        {
            _memoryView = true;
            Present(new HistoryLoad(recent.Items, 0));
        }
        else ShowGate();
    }

    public void DisposePanel()
    {
        if (_closed) return;
        _closed = true;
        _closing.Cancel();
        _timer.Stop();
        ClearQuickDetails();
        if (!_busy) { Lock(); _closing.Dispose(); }
    }

    public void CheckExpiration()
    {
        if (!_closed && _session is not null && !_vault.IsUnlocked)
        {
            if (_busy) { _expired = true; Browser.Visibility = Visibility.Collapsed; }
            else { Lock(); _onLocked?.Invoke(); }
        }
    }

    private async void ResumeSession()
    {
        if (_busy || _closed || _session is not null) return;
        SetBusy(true);
        try
        {
            var data = await Task.Run<(HistoryVault.HistorySession Session, HistoryLoad Data)?>(() =>
            {
                var session = _vault.Resume();
                if (session is null) return null;
                try { return (Session: session, Data: session.Read(_closing.Token)); }
                catch { session.Dispose(); throw; }
            });
            if (data is null || _closed || !_vault.IsUnlocked)
            {
                data?.Session.Dispose();
                if (!_closed) { Status.Text = ""; PasswordInput.Focus(); }
                return;
            }
            _session = data.Value.Session;
            Present(data.Value.Data);
        }
        catch (Exception error) when (HistoryStorage.IsStorageError(error)) { Status.Text = "无法恢复解锁，请输入密码。"; }
        catch (OperationCanceledException) when (_closed) { }
        finally { SetBusy(false); }
    }

    private void Release() { _session?.Dispose(); _session = null; _records = []; }
    private void Lock()
    {
        _resetting = false;
        _legacyPasswords.Clear();
        ClearQuickDetails();
        _memoryView = false;
        _pendingRefresh = false;
        Release();
        Records.ItemsSource = null;
        SearchInput.Text = "";
        DetailFields.Children.Clear();
        DetailTitle.Text = "";
        RestoreButton.Visibility = Visibility.Collapsed;
        Status.Text = "";
        ShowGate();
        if (!_closed) PasswordInput.Focus();
    }

    private void ShowGate()
    {
        bool setup = !_vault.IsConfigured;
        Gate.Visibility = Visibility.Visible;
        Browser.Visibility = Visibility.Collapsed;
        bool recovery = false;
        try { recovery = _vault.HasRecovery; }
        catch (Exception error) when (HistoryStorage.IsStorageError(error)) { Status.Text = "无法读取找回设置。"; }
        EnableRecovery.IsChecked = SavedCode.IsChecked = false;
        RecoveryEmail.Text = IssuedCode.Text = RecoveryCode.Password = "";
        Forgot.Visibility = recovery && !_changing ? Visibility.Visible : Visibility.Collapsed;
        EnableRecovery.Visibility = setup || _changing ? Visibility.Visible : Visibility.Collapsed;
        RecoveryPanel.Visibility = Visibility.Collapsed;
        PasswordInput.Visibility = Visibility.Visible;
        PasswordCaption.Visibility = Visibility.Visible;
        GateTitle.Text = _changing ? "修改专属密码" : setup ? "启用加密历史" : "解锁加密历史";
        GateDescription.Text = _changing ? "输入当前密码和新密码。只设置找回时，新密码可与当前密码相同。"
            : setup ? $"将本次会话的 {_recent?.Items.Length ?? 0} 条记录和今后识别的账号、密码、随机密码及 2FA 加密保存在本机。密码至少 6 位，可用纯数字。建议启用找回。"
            : "解锁后 24 小时内免输密码。点击「锁定」可立即结束。";
        PasswordCaption.Text = _changing ? "当前密码" : "专属密码";
        NewPasswordPanel.Visibility = setup || _changing ? Visibility.Visible : Visibility.Collapsed;
        NewPasswordCaption.Text = _changing ? "新密码" : "再次输入专属密码";
        ConfirmPasswordPanel.Visibility = _changing ? Visibility.Visible : Visibility.Collapsed;
        CancelChange.Visibility = _changing ? Visibility.Visible : Visibility.Collapsed;
        Submit.Content = _changing ? "保存新密码" : setup ? "启用并解锁" : "解锁";
        PasswordInput.Password = "";
        NewPassword.Password = "";
        ConfirmPassword.Password = "";
    }

    private void RecoveryToggle_Click(object sender, RoutedEventArgs args)
    {
        bool show = EnableRecovery.IsChecked == true;
        RecoveryPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        IssuedCode.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SavedCode.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        RecoveryCode.Visibility = Visibility.Collapsed;
        RecoveryHint.Text = "请单独保存下方恢复码。找回时需同时输入邮箱和恢复码，仅本机核对。";
        IssuedCode.Text = show ? HistoryVault.CreateRecoveryCode() : "";
        SavedCode.IsChecked = false;
    }

    private void Forgot_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || _resetting) return;
        _resetting = true;
        GateTitle.Text = "重设专属密码";
        GateDescription.Text = "在本机核对预设邮箱和恢复码。新密码至少 6 位，原有记录会保留。";
        PasswordInput.Password = "";
        NewPasswordCaption.Text = "新密码";
        RecoveryHint.Text = "设置时保存的 32 位恢复码";
        Submit.Content = "重设并解锁";
        Status.Text = "";
        PasswordInput.Visibility = Visibility.Collapsed;
        PasswordCaption.Visibility = Visibility.Collapsed;
        Forgot.Visibility = Visibility.Collapsed;
        IssuedCode.Visibility = Visibility.Collapsed;
        SavedCode.Visibility = Visibility.Collapsed;
        NewPasswordPanel.Visibility = Visibility.Visible;
        ConfirmPasswordPanel.Visibility = Visibility.Visible;
        CancelChange.Visibility = Visibility.Visible;
        RecoveryPanel.Visibility = Visibility.Visible;
        RecoveryCode.Visibility = Visibility.Visible;
        RecoveryEmail.Focus();
    }

    private async void Submit_Click(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        bool setup = !_vault.IsConfigured;
        if (setup && (_resetting || _changing))
        {
            _changing = false;
            Lock();
            Status.Text = "找不到原加密库，请确认目录。";
            return;
        }
        string password = PasswordInput.Password;
        string newPassword = NewPassword.Password;
        string confirm = ConfirmPassword.Password;
        Status.Text = "";
        bool resetting = _resetting;
        bool enroll = EnableRecovery.IsChecked == true && (setup || _changing);
        string? email = enroll || resetting ? RecoveryEmail.Text ?? "" : null;
        string? code = resetting ? RecoveryCode.Password ?? "" : enroll ? IssuedCode.Text : null;
        if ((enroll || resetting) && string.IsNullOrWhiteSpace(email)) { Status.Text = "请填写用于找回的邮箱。"; return; }
        if (enroll && SavedCode.IsChecked != true) { Status.Text = "请先单独保存恢复码并勾选确认。"; return; }
        if ((setup && (!HistoryVault.IsValidPassword(password) || password != newPassword)) ||
            ((_changing || resetting) && (!HistoryVault.IsValidPassword(newPassword) || newPassword != confirm)))
        {
            Status.Text = "请使用至少 6 位的密码，并确认两次输入一致。";
            return;
        }
        PasswordInput.Password = NewPassword.Password = ConfirmPassword.Password = "";
        RecoveryCode.Password = "";
        string unlockPassword = _changing || resetting ? newPassword : password;
        bool changing = _changing;
        SetBusy(true);
        try
        {
            if (setup) await Task.Run(() => _vault.Setup(password, email, code));
            var pending = _recent?.Items ?? [];
            var result = await Task.Run(() =>
            {
                if (resetting) _vault.ResetPassword(email!, code!, newPassword);
                else if (changing) _vault.ChangePassword(password, newPassword, email, code);
                var session = _vault.UnlockForDay(unlockPassword);
                try
                {
                    int saved = _vault.Capture(pending);
                    return (Session: session, Data: session.Read(_closing.Token), Saved: saved);
                }
                catch { session.Dispose(); throw; }
            });
            if (result.Saved == pending.Length) _recent?.Clear();
            if (_closed || !_vault.IsUnlocked) { result.Session.Dispose(); return; }
            Release();
            _session = result.Session;
            _resetting = _changing = false;
            RecoveryEmail.Text = IssuedCode.Text = "";
            SavedCode.IsChecked = EnableRecovery.IsChecked = false;
            Present(result.Data);
        }
        catch (ArgumentException) { Status.Text = "请检查邮箱格式和 32 位恢复码。"; }
        catch (CryptographicException) { Status.Text = resetting ? "邮箱或恢复码不匹配，请核对后重试。" : "密码有误，或加密历史文件无法验证。"; }
        catch (Exception error) when (HistoryStorage.IsStorageError(error)) { Status.Text = "无法打开加密历史，请检查存储目录。"; }
        catch (OperationCanceledException) when (_closed) { }
        finally { SetBusy(false); }
    }

    private void Present(HistoryLoad result, bool automatic = false)
    {
        _records = _recentOnly ? RecentAccounts.Latest(result.Records) : result.Records;
        BrowserTitle.Text = _recentOnly ? "最近账号" : "加密历史";
        SaveRecentButton.Visibility = _memoryView ? Visibility.Visible : Visibility.Collapsed;
        CaptureButton.Visibility = !_memoryView ? Visibility.Visible : Visibility.Collapsed;
        LockButton.Visibility = !_memoryView ? Visibility.Visible : Visibility.Collapsed;
        ChangeButton.Visibility = !_memoryView ? Visibility.Visible : Visibility.Collapsed;
        Refresh.Visibility = !_memoryView ? Visibility.Visible : Visibility.Collapsed;
        _unreadable = result.UnreadableCount;
        Gate.Visibility = Visibility.Collapsed;
        Browser.Visibility = Visibility.Visible;
        UpdateFilter();
        if (!_memoryView) UpdateRecording();
        if (!automatic) SearchInput.Focus();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Gate.IsEnabled = !busy;
        Submit.IsEnabled = Refresh.IsEnabled = LockButton.IsEnabled = ChangeButton.IsEnabled = CaptureButton.IsEnabled = CancelChange.IsEnabled = !busy;
        if (busy) Status.Text = "正在处理…";
        if (_closed && !busy) { Lock(); _closing.Dispose(); }
        else if (!busy && _expired) { _expired = false; Lock(); _onLocked?.Invoke(); }
        else if (!busy && _pendingRefresh) { _pendingRefresh = false; OnCaptured(); }
    }

    public void OnCaptured()
    {
        if (_closed) return;
        if (_busy) { _pendingRefresh = true; return; }
        if (_memoryView && _recent is not null) Present(new HistoryLoad(_recent.Items, 0), true);
        else if (_session is not null) RefreshRecords(automatic: true);
    }

    private void SaveRecent_Click(object sender, RoutedEventArgs args) => Lock();
    private void Refresh_Click(object sender, RoutedEventArgs args) => RefreshRecords();
    private async void RefreshRecords(bool automatic = false)
    {
        if (_busy || _session is not { } session) return;
        SetBusy(true);
        try
        {
            var data = await Task.Run(() => session.Read(_closing.Token));
            if (!_closed && _vault.IsUnlocked) Present(data, automatic);
            else if (!_closed) _expired = true;
        }
        catch (Exception error) when (HistoryStorage.IsStorageError(error)) { Status.Text = "无法读取历史记录。"; }
        catch (OperationCanceledException) when (_closed) { }
        finally { SetBusy(false); }
    }

    private void UpdateFilter()
    {
        if (!_memoryView && _session is null) return;
        var query = (SearchInput.Text ?? "").Trim();
        var matches = _records.Where(record => record.Matches(query)).ToArray();
        var selected = Records.SelectedItem as HistoryRecord;
        Records.ItemsSource = matches;
        int index = selected is null ? -1 : Array.IndexOf(matches, selected);
        Records.SelectedIndex = index >= 0 ? index : matches.Length > 0 ? 0 : -1;
        if (Records.SelectedItem is { } item) Records.ScrollIntoView(item);
        Status.Text = _unreadable > 0 ? $"找到 {matches.Length} 条 · {_unreadable} 条无法读取"
            : matches.Length == 0 ? "没有匹配的历史记录" : $"找到 {matches.Length} 条";
        if (_recentOnly && _unreadable == 0 && query.Length == 0)
            Status.Text = $"{matches.Length} / {RecentAccounts.Limit} 条 · " + (_memoryView
                ? "仅本次会话，启用加密保存后可跨重启查看" : "本机加密保存 · 完整历史可在设置中查看");
    }

    private void Search_Changed(object sender, TextChangedEventArgs args) => UpdateFilter();
    private void Lock_Click(object sender, RoutedEventArgs args) => ManualLock();
    private void ManualLock()
    {
        if (_busy) return;
        _vault.ForgetUnlock();
        Lock();
        _onLocked?.Invoke();
    }
    private void Change_Click(object sender, RoutedEventArgs args) { _changing = true; Lock(); }
    private void Cancel_Click(object sender, RoutedEventArgs args) { _changing = false; Lock(); }

    private void UpdateRecording()
    {
        try { CaptureButton.Content = _vault.IsRecording ? "暂停记录" : "继续记录"; }
        catch (Exception error) when (HistoryStorage.IsStorageError(error)) { Status.Text = "无法读取记录开关。"; }
    }

    private void Capture_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            bool enable = !_vault.IsRecording;
            _vault.SetRecording(enable);
            UpdateRecording();
            Status.Text = enable ? "已继续记录" : "已暂停记录";
        }
        catch (Exception error) when (HistoryStorage.IsStorageError(error)) { Status.Text = "无法更新记录开关。"; }
    }

    private void Selected_Changed(object sender, SelectionChangedEventArgs args)
    {
        ClearQuickDetails();
        DetailFields.Children.Clear();
        DetailTitle.Text = "选择一条记录";
        RestoreButton.Visibility = Visibility.Collapsed;
        if ((!_memoryView && _session is null) || Records.SelectedItem is not HistoryRecord record) return;
        RestoreButton.Visibility = _restore is not null ? Visibility.Visible : Visibility.Collapsed;
        DetailTitle.Text = record.Subtitle;
        QuickDetails.Visibility = Visibility.Visible;
        DetailScroll.ScrollToTop();
        _selectedOtp = record.Restore()?.Otp;
        UpdateLiveCode();
        if (_selectedOtp is not null) _codeTimer.Start();
        RecordPassword.Text = PasswordFor(record);
        foreach (var field in record.Fields)
            AddField(field.Label, field.Value);

        AddField("原始记录", record.Original);
    }

    private string PasswordFor(HistoryRecord record)
    {
        if (record.GeneratedPassword is { Length: > 0 } saved) return saved;
        if (!_legacyPasswords.TryGetValue(record, out string? value))
            _legacyPasswords[record] = value = RandomPasswordGenerator.Generate();
        return value;
    }

    private void ClearQuickDetails()
    {
        _codeTimer.Stop();
        _selectedOtp = null;
        LiveValue.Text = RecordPassword.Text = "";
        QuickDetails.Visibility = Visibility.Collapsed;
    }

    private void UpdateLiveCode()
    {
        if (_selectedOtp is not { } otp)
        {
            LiveValue.Text = "未提供 2FA";
            LiveCode.IsEnabled = false;
            OtpCaption.Text = "当前 2FA";
            return;
        }
        var now = DateTimeOffset.UtcNow;
        LiveValue.Text = Totp.Generate(otp, now);
        LiveCode.IsEnabled = true;
        OtpCaption.Text = $"当前 2FA · {Totp.SecondsRemaining(otp, now)} 秒后刷新";
    }

    private async void LiveCode_Click(object sender, RoutedEventArgs args)
    {
        UpdateLiveCode();
        if (_selectedOtp is not null) await CopyDetail(LiveValue.Text!);
    }

    private async void RandomCopy_Click(object sender, RoutedEventArgs args) => await CopyDetail(RecordPassword.Text!);

    private async Task CopyDetail(string value)
    {
        if (_closed || (!_memoryView && _session is null) || string.IsNullOrEmpty(value)) return;
        bool copied = await _copy(value);
        if (!_closed && (_memoryView || _session is not null)) Status.Text = copied ? "已复制" : "剪贴板暂不可用";
    }

    private void Restore_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || (!_memoryView && _session is null) || Records.SelectedItem is not HistoryRecord record) return;
        if (record.Restore() is not { } account) { Status.Text = "无法重新解析，可在这里复制原始记录。"; return; }
        _restore?.Invoke(account with { GeneratedPassword = PasswordFor(record) });
        _back?.Invoke();
    }

    private void AddField(string label, string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        DetailFields.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 10, 0, 2) });
        var button = new Button
        {
            Content = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap },
            Style = (Style)FindResource("CopyTextButton"), ToolTip = "点击复制"
        };
        System.Windows.Automation.AutomationProperties.SetName(button, "复制" + label);
        button.Click += async (_, _) =>
        {
            await CopyDetail(value);
        };
        DetailFields.Children.Add(button);
    }

    private void Gate_KeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            Submit_Click(sender, new RoutedEventArgs());
        }
    }
}
