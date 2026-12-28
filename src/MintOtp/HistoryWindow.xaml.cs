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

public partial class HistoryWindow : Window
{
    private readonly HistoryVault _vault;
    private readonly RecentAccounts? _recent;
    private readonly bool _recentOnly;
    private readonly Action<ParsedAccount>? _restore;
    private bool _memoryView, _pendingRefresh;
    private readonly Func<string, Task<bool>> _copy;
    private readonly CancellationTokenSource _closing = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private HistoryVault.HistorySession? _session;
    private HistoryRecord[] _records = [];
    private long _lastActivity;
    private int _unreadable;
    private bool _busy, _changing, _closed;

    public HistoryWindow(HistoryVault vault, Func<string, Task<bool>> copy, RecentAccounts? recent = null,
        bool recentOnly = false, Action<ParsedAccount>? restore = null)
    {
        InitializeComponent();
        _vault = vault;
        _recent = recent;
        _recentOnly = recentOnly;
        _restore = restore;
        if (recentOnly) Title = "Mint · 最近账号";
        _copy = copy;
        _timer.Tick += (_, _) =>
        {
            if (!_busy && _session is not null &&
                Environment.TickCount64 - _lastActivity >= TimeSpan.FromMinutes(5).TotalMilliseconds)
                Lock();
        };
        PreviewMouseDown += (_, _) => Touch();
        PreviewMouseWheel += (_, _) => Touch();
        PreviewKeyDown += (_, args) => { Touch(); if (args.Key == Key.Escape && !_busy) { Lock(); args.Handled = true; } };
        Closed += (_, _) =>
        {
            _closed = true;
            _closing.Cancel();
            _timer.Stop();
            if (!_busy) { Lock(); _closing.Dispose(); }
        };
        Loaded += (_, _) => { if (_memoryView) SearchInput.Focus(); else PasswordInput.Focus(); };
        if (recentOnly && !vault.IsConfigured && recent is not null)
        {
            _memoryView = true;
            Present(new HistoryLoad(recent.Items, 0));
        }
        else ShowGate();
        _timer.Start();
    }

    private void Touch() => _lastActivity = Environment.TickCount64;
    private void Release() { _session?.Dispose(); _session = null; _records = []; }
    private void Lock()
    {
        _memoryView = false;
        _pendingRefresh = false;
        Release();
        Records.ItemsSource = null;
        SearchInput.Text = "";
        DetailFields.Children.Clear();
        DetailTitle.Text = "";
        Status.Text = "";
        ShowGate();
        if (!_closed) PasswordInput.Focus();
    }

    private void ShowGate()
    {
        bool setup = !_vault.IsConfigured;
        Gate.Visibility = Visibility.Visible;
        Browser.Visibility = Visibility.Collapsed;
        GateTitle.Text = _changing ? "修改专属密码" : setup ? "启用加密历史" : "解锁加密历史";
        GateDescription.Text = _changing ? "输入当前密码和新密码。历史记录会保留。"
            : setup ? $"将本次会话的 {_recent?.Items.Length ?? 0} 条记录和今后识别的账号、密码、随机密码及 2FA 加密保存在本机。专属密码至少 12 个字符，忘记后无法恢复。"
            : "输入专属密码，查看和搜索已保存的记录。";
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

    private async void Submit_Click(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        bool setup = !_vault.IsConfigured;
        string password = PasswordInput.Password;
        string newPassword = NewPassword.Password;
        string confirm = ConfirmPassword.Password;
        Status.Text = "";
        if ((setup && (!HistoryVault.IsValidPassword(password) || password != newPassword)) ||
            (_changing && (!HistoryVault.IsValidPassword(newPassword) || newPassword != confirm)))
        {
            Status.Text = "请使用至少 12 个字符的密码，并确认两次输入一致。";
            return;
        }
        PasswordInput.Password = NewPassword.Password = ConfirmPassword.Password = "";
        string unlockPassword = _changing ? newPassword : password;
        bool changing = _changing;
        SetBusy(true);
        try
        {
            if (setup) await Task.Run(() => _vault.Setup(password));
            var pending = _recent?.Items ?? [];
            var result = await Task.Run(() =>
            {
                if (changing) _vault.ChangePassword(password, newPassword);
                var session = _vault.Unlock(unlockPassword);
                try
                {
                    int saved = _vault.Capture(pending);
                    return (Session: session, Data: session.Read(_closing.Token), Saved: saved);
                }
                catch { session.Dispose(); throw; }
            });
            if (result.Saved == pending.Length) _recent?.Clear();
            if (_closed) { result.Session.Dispose(); return; }
            Release();
            _session = result.Session;
            _changing = false;
            Present(result.Data);
        }
        catch (CryptographicException) { Status.Text = "密码有误，或加密历史文件无法验证。"; }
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
        if (!automatic) { SearchInput.Focus(); Touch(); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Submit.IsEnabled = Refresh.IsEnabled = LockButton.IsEnabled = ChangeButton.IsEnabled = CaptureButton.IsEnabled = CancelChange.IsEnabled = !busy;
        if (busy) Status.Text = "正在处理…";
        if (_closed && !busy) { Lock(); _closing.Dispose(); }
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
            if (!_closed) Present(data, automatic);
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
        Records.ItemsSource = matches;
        Records.SelectedIndex = matches.Length > 0 ? 0 : -1;
        if (matches.Length > 0) Records.ScrollIntoView(matches[0]);
        Status.Text = _unreadable > 0 ? $"找到 {matches.Length} 条 · {_unreadable} 条无法读取"
            : matches.Length == 0 ? "没有匹配的历史记录" : $"找到 {matches.Length} 条";
        if (_recentOnly && _unreadable == 0 && query.Length == 0)
            Status.Text = $"{matches.Length} / {RecentAccounts.Limit} 条 · " + (_memoryView
                ? "仅本次会话，启用加密保存后可跨重启查看" : "本机加密保存 · 完整历史可在设置中查看");
    }

    private void Search_Changed(object sender, TextChangedEventArgs args) => UpdateFilter();
    private void Lock_Click(object sender, RoutedEventArgs args) => Lock();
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
        DetailFields.Children.Clear();
        DetailTitle.Text = "选择一条记录";
        RestoreButton.Visibility = Visibility.Collapsed;
        if ((!_memoryView && _session is null) || Records.SelectedItem is not HistoryRecord record) return;
        RestoreButton.Visibility = _restore is not null ? Visibility.Visible : Visibility.Collapsed;
        DetailTitle.Text = record.Subtitle;
        foreach (var field in record.Fields)
            AddField(field.Label, field.Value);
        if (record.GeneratedPassword is { Length: > 0 } password) AddField("识别时的随机密码", password);
        AddField("原始记录", record.Original);
    }

    private void Restore_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || (!_memoryView && _session is null) || Records.SelectedItem is not HistoryRecord record) return;
        if (record.Restore() is not { } account) { Status.Text = "无法重新解析，可在这里复制原始记录。"; return; }
        _restore?.Invoke(account);
        Close();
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
            if (!_memoryView && _session is null) return;
            Touch();
            bool copied = await _copy(value);
            if (!_closed && (_memoryView || _session is not null)) Status.Text = copied ? "已复制" : "剪贴板暂不可用";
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
