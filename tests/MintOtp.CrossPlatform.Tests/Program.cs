using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using MintOtp.Desktop;
using MintOtp.Core;
using MintOtp.Services;

AppLog.Initialize("avalonia-ui-test", Path.Combine(Environment.CurrentDirectory, "artifacts", "cross-platform-qa", "diagnostics"));
AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
int checks = 0, exitCode = 1;
using var stop = new CancellationTokenSource();
Dispatcher.UIThread.Post(async () =>
{
    MainWindow? window = null;
    try
    {
        var settings = new AppSettings { MonitorClipboard = false, AutoShow = false, CloseToTray = true };
        var vault = new HistoryVault(Path.Combine(Environment.CurrentDirectory, "artifacts", "vault-ui", Guid.NewGuid().ToString("N")));
        window = new MainWindow(settings, vault);
        window.Show();
        await Task.Delay(100);
        Check(window.ParseText("hello@example.com-Pass!2026--字符A---JBSWY3DPEHPK3PXP----backup@example.com-----字符B"), "Parse shared source");
        Check(window.DisplayedFields.Count == 6, "Six independent fields");
        Check(window.DisplayedFields.Count(f => f.Label.StartsWith("邮箱")) == 2, "Multiple emails");
        Check(window.DisplayedFields.Any(f => f.Label == "密码" && f.Value == "Pass!2026"), "Plaintext password");
        Check(window.DisplayedFields.Any(f => f.Label == "2FA 密钥" && f.Value == "JBSWY3DPEHPK3PXP"), "Full plaintext key");
        Check(window.FindControl<TextBlock>("RandomPasswordValue")!.Text?.Length is >= 9 and <= 16, "Shared password rules generate variable length");
        Check(window.FindControl<Button>("RandomPasswordDisplayButton")!.HorizontalContentAlignment == Avalonia.Layout.HorizontalAlignment.Center &&
            window.FindControl<TextBlock>("RandomPasswordValue")!.TextAlignment == TextAlignment.Center, "Password centered in cross-platform layout");
        string? password = window.FindControl<TextBlock>("RandomPasswordValue")!.Text;
        Check(!window.ParseText("123456", automatic: true) && window.FindControl<TextBlock>("RandomPasswordValue")!.Text == password, "Bare numeric code ignored without replacing password");
        var rows = window.FindControl<StackPanel>("FieldsList")!.Children.OfType<Grid>().ToArray();
        Check(rows.Length == 6 && rows.All(g => g.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Count() == 1), "Click-to-copy field values");
        Check(window.FindControl<Button>("CopyCodeButton") is null && window.FindControl<Button>("CopyRandomPasswordButton") is null, "Separate copy actions removed");
        window.UpdateCode(DateTimeOffset.FromUnixTimeSeconds(1234567890));
        Check(window.DisplayedCode.Replace(" ", "").Length == 6, "Six digit code");
        await Capture(window, "mac-layout-full.png");
        Check(await window.CopyValueAsync("Pass!2026", "密码"), "Clipboard write");
        var clipboard = TopLevel.GetTopLevel(window)!.Clipboard!;
        Check(await clipboard.TryGetTextAsync() == "Pass!2026", "Field copy contains exact value");
        window.Topmost = true;
        Check(window.Topmost, "Window topmost state");
        for (int i = 0; i < 6; i++)
        {
            window.Close(); Check(!window.IsVisible, "Close hides window");
            window.RestoreWindow(); Check(window.IsVisible, "Restore retains usable window");
        }
        Check(window.DisplayedFields.Count == 6, "Restore retains plaintext fields");
        settings.CompactMode = true; window.ApplyCompact(true);
        await Capture(window, "mac-layout-mini.png");
        Check(window.Width == 304 && window.Height == 156, "Mini geometry");
        Check(window.FindControl<TextBlock>("MiniSecret")!.Text == "JBSW … 3PXP", "Mini key head and tail");
        Check(window.FindControl<Grid>("MiniPanel")!.IsVisible && !window.FindControl<ScrollViewer>("MainScroll")!.IsVisible, "Mini excludes full view");
        var miniCodeButton = window.FindControl<Button>("MiniCodeButton")!;
        var miniPasswordButton = window.FindControl<Button>("MiniPasswordButton")!;
        var miniPasswordValue = window.FindControl<TextBlock>("MiniPasswordValue")!;
        Check(miniPasswordButton.IsEnabled && miniPasswordValue.Text == password, "Mini displays the current password with its own copy target");
        Check(miniCodeButton.Bounds.Left == miniPasswordButton.Bounds.Left &&
            miniCodeButton.Bounds.Right == miniPasswordButton.Bounds.Right &&
            miniCodeButton.Bounds.Bottom <= miniPasswordButton.Bounds.Top, "Mini copy targets align without overlap");
        miniPasswordButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(50);
        Check(await clipboard.TryGetTextAsync() == password, "Mini password click copies the exact password");
        miniCodeButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(50);
        Check((await clipboard.TryGetTextAsync()) is { Length: 6 } copiedCode && copiedCode.All(char.IsAsciiDigit), "Mini code click copies six unspaced digits");
        Check(!window.FindControl<Button>("MiniExpand")!.IsVisible, "Mini hides credentials by default");
        window.FindControl<ToggleSwitch>("SettingMiniAccount")!.IsChecked = true;
        Check(settings.MiniAccountEnabled, "Settings switch enables mini credentials");
        window.ParseText("first@example.com----DemoOne!----JBSWY3DPEHPK3PXP\nnext@example.com----DemoTwo!----JBSWY3DPEHPK3PXP");
        string generated = window.FindControl<TextBlock>("MiniPasswordValue")!.Text!;
        window.FindControl<Button>("MiniExpand")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(100);
        Check(window.Height == 242 && window.FindControl<TextBlock>("MiniAccountText")!.Text == "first@example.com" &&
            window.FindControl<TextBlock>("MiniOriginalPasswordText")!.Text == "DemoOne!" && window.FindControl<TextBlock>("MiniPasswordValue")!.Text == generated,
            "Expanding adds the first original login below the unchanged random password");
        window.FindControl<Button>("MiniOriginalPasswordButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(50);
        Check(await clipboard.TryGetTextAsync() == "DemoOne!", "Original password button copies the first login only");
        window.FindControl<Button>("MiniAccountButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(50);
        Check(await clipboard.TryGetTextAsync() == "first@example.com", "Mini account button copies the first login");
        await Capture(window, "mac-mini-expanded.png");
        window.FindControl<Button>("MiniExpand")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(window.Height == 156 && string.IsNullOrEmpty(window.FindControl<TextBlock>("MiniOriginalPasswordText")!.Text), "Collapse clears original password");
        Check(window.ParseText("otpauth://totp/demo?secret=JBSWY3DPEHPK3PXP&digits=8"), "URI imported");
        window.UpdateCode(DateTimeOffset.FromUnixTimeSeconds(1234567890));
        Check(window.DisplayedCode.Replace(" ", "").Length == 8, "Eight digit code");
        Check(miniPasswordValue.Text is { Length: >= 9 and <= 16 } newPassword && newPassword != password, "Bare 2FA automatically refreshes mini password");
        await Capture(window, "mac-layout-mini-eight.png");
        Check(!window.ParseText("user-password-invalid", automatic: true) && window.DisplayedFields.Any(f => f.Value == "JBSWY3DPEHPK3PXP"), "Invalid automatic input keeps key");
        window.ClearSession();
        Check(window.DisplayedFields.Count == 0 && !window.FindControl<Button>("MiniCodeButton")!.IsEnabled, "Clear removes all secret data");
        settings.CompactMode = false; window.ApplyCompact(false);
        window.ParseText("JBSWY3DPEHPK3PXP");
        Check(window.DisplayedFields.Count == 1, "Standalone key removes obsolete rows");
        string longValue = new('长', 150);
        window.ParseText($"a@example.com-password-JBSWY3DPEHPK3PXP-{longValue}");
        Check(window.DisplayedFields[^1].Value == longValue, "Long fields kept complete");
        var lastText = (TextBlock)window.FindControl<StackPanel>("FieldsList")!.Children.OfType<Grid>().Last().Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single().Content!;
        Check(lastText.TextWrapping == TextWrapping.Wrap && lastText.TextTrimming == TextTrimming.None, "Long fields wrap");
        window.ParseText("a@example.com-pw-JBSWY3DPEHPK3PXP\nb@example.com-pw-GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
        Check(window.FindControl<StackPanel>("AccountList")!.Children.Count == 2, "Batch list");
        Check(window.FindControl<Button>("OpenLogsButton")!.IsEnabled, "Settings expose the log folder action");
        Check(window.FindControl<Button>("CheckUpdateButton")!.IsEnabled && !window.FindControl<Button>("DownloadUpdateButton")!.IsEnabled,
            "Update check is available and download requires a verified release");
        Check(Equals(ToolTip.GetTip(window.FindControl<TextBlock>("LogStatusText")!), AppLog.DirectoryPath), "Tooltip shows the actual log directory");
        window.FindControl<Border>("SettingsPanel")!.IsVisible = true;
        await Task.Delay(50);
        window.FindControl<Button>("DownloadUpdateButton")!.BringIntoView();
        await Task.Delay(100);
        await Capture(window, "mac-layout-settings-logs.png");
        Check(window.FindControl<TextBlock>("LogStatusText")!.Text == "日志可读写 · 更新后保留", "Cross-platform log archive is writable");
        string diagnostics = string.Join("\n", Directory.GetFiles(AppLog.ArchiveDirectory, "*.log").Select(File.ReadAllText));
        Check(diagnostics.Contains("app.started") && !diagnostics.Contains("app.startup_failed"), "Avalonia window reaches startup completion");
        Check(diagnostics.Contains("input.parse_completed") && diagnostics.Contains("clipboard.copy_completed"), "Cross-platform operations produce persistent logs");
        Check(!diagnostics.Contains("JBSWY3DPEHPK3PXP") && !diagnostics.Contains("Pass!2026") && !diagnostics.Contains(password!), "Cross-platform logs omit all sensitive values");
        window.FindControl<Border>("SettingsPanel")!.IsVisible = false;
        window.ClearSession();
        window.ParseText("first@example.com-DemoOne!", true);
        window.ParseText("next@example.com-DemoTwo!", true);
        window.ParseText("first@example.com-DemoOne!", true);
        window.ParseText("first@example.com-DemoOne!", true);
        Check((string?)window.FindControl<Button>("RecentTab")!.Content == "账号 · 2", "Recent count deduplicates separate copies");
        window.FindControl<Button>("RecentTab")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(100);
        Check(!window.OwnedWindows.Any(), "No new window for accounts");
        var recentDialog = (HistoryPanel)window.FindControl<ContentControl>("AccountHost")!.Content!;
        var recentList = recentDialog.FindControl<ListBox>("Records")!;
        Check(recentList.Items.Count == 2 && ((HistoryRecord)recentList.Items[0]!).Account == "first@example.com", "Account tab promotes repeated copies");
        recentList.SelectedIndex = 1;
        await Capture(window, "mac-recent-accounts.png");
        recentDialog.FindControl<Button>("RestoreButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(100);
        Check(window.DisplayedFields.Any(f => f.Value == "DemoTwo!"), "Opening an account restores actual data");
        var recent = (RecentAccounts)typeof(MainWindow).GetField("_recent", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(window)!;
        Check(recent.Items[0].Account == "first@example.com", "Opening a record does not change copy order");
        const string passphrase = "Demo vault test phrase";
        string copied = "";
        var history = new HistoryPanel(vault, value => { copied = value; return Task.FromResult(true); }, recent, true);
        window.FindControl<Button>("RecentTab")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var host = window.FindControl<ContentControl>("AccountHost")!;
        host.Content = history;
        await Task.Delay(100);
        try
        {
            Click("SaveRecentButton");
            await Capture(window, "mac-history-setup.png");
            history.FindControl<TextBox>("PasswordInput")!.Text = passphrase;
            history.FindControl<TextBox>("NewPassword")!.Text = passphrase;
            Click("Submit");
            await WaitForChange(() => history.FindControl<Grid>("Browser")!.IsVisible);
            Check(history.FindControl<ListBox>("Records")!.Items.Count == 2 && recent.Items.Length == 0, "First setup transfers session accounts to encrypted storage");
            Click("LockButton");
            window.ParseText("vault@example.com----DemoHistory!----JBSWY3DPEHPK3PXP", automatic: true);
            history.FindControl<TextBox>("PasswordInput")!.Text = passphrase;
            Click("Submit");
            await WaitForChange(() => history.FindControl<Grid>("Browser")!.IsVisible);
            var search = history.FindControl<TextBox>("SearchInput")!;
            var records = history.FindControl<ListBox>("Records")!;
            Check(records.Items.Count == 3 && ((HistoryRecord)records.Items[0]!).Account == "vault@example.com", "Locked capture precedes imported records");
            var selectionTime = DateTimeOffset.UtcNow;
            search.Text = "DemoHistory!";
            await Task.Delay(100);
            Check(records.Items.Count == 1, "History search finds the complete credential record");
            var selectedRecord = (HistoryRecord)records.SelectedItem!;
            Check(history.FindControl<TextBlock>("RecordPassword")!.Text == selectedRecord.GeneratedPassword && selectedRecord.GeneratedPassword is not null, "Random password follows selection");
            var otp = selectedRecord.Restore()!.Otp!;
            var assertionTime = DateTimeOffset.UtcNow;
            string? displayedCode = history.FindControl<TextBlock>("LiveValue")!.Text;
            // The UI may render on the preceding TOTP interval while the test awaits layout.
            Check(displayedCode == Totp.Generate(otp, assertionTime) ||
                displayedCode == Totp.Generate(otp, selectionTime), "Selected account shows a live code");
            Click("RandomCopy");
            Check(copied == selectedRecord.GeneratedPassword, "Selected random password copies");
            Click("LiveCode");
            Check(copied == history.FindControl<TextBlock>("LiveValue")!.Text, "Live OTP copies");
            var copy = history.FindControl<StackPanel>("DetailFields")!.Children.OfType<Button>()
                .Single(button => ((TextBlock)button.Content!).Text == "JBSWY3DPEHPK3PXP");
            copy.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Check(copied == "JBSWY3DPEHPK3PXP", "History copies the full 2FA secret");
            search.Text = "vault@example.com";
            await Capture(window, "mac-history-search.png");
            Click("ChangeButton");
            history.FindControl<TextBox>("PasswordInput")!.Text = passphrase;
            history.FindControl<TextBox>("NewPassword")!.Text = history.FindControl<TextBox>("ConfirmPassword")!.Text = "492870";
            history.FindControl<CheckBox>("EnableRecovery")!.IsChecked = true;
            Click("EnableRecovery");
            history.FindControl<TextBox>("RecoveryEmail")!.Text = "demo@example.com";
            string recovery = history.FindControl<TextBox>("IssuedCode")!.Text!;
            history.FindControl<CheckBox>("SavedCode")!.IsChecked = true;
            Click("Submit");
            await WaitForChange(() => history.FindControl<Grid>("Browser")!.IsVisible);
            Check(vault.HasRecovery && recovery.Length == 32, "Existing vault can enroll recovery with a six-digit password");
            Click("LockButton");
            Click("Forgot");
            history.FindControl<TextBox>("RecoveryEmail")!.Text = "demo@example.com";
            history.FindControl<TextBox>("RecoveryCode")!.Text = recovery;
            history.FindControl<TextBox>("NewPassword")!.Text = history.FindControl<TextBox>("ConfirmPassword")!.Text = "837294";
            Click("Submit");
            await WaitForChange(() => history.FindControl<Grid>("Browser")!.IsVisible);
            Check(records.Items.Count == 3 && history.FindControl<TextBlock>("RecordPassword")!.Text == selectedRecord.GeneratedPassword,
                "Reset keeps the selected account password and all records");
            Click("LockButton");
            Check(records.Items.Count == 0 && string.IsNullOrEmpty(search.Text), "Locked history removes decrypted controls");
            history.FindControl<TextBox>("PasswordInput")!.Text = "837294";
            Click("Submit");
            await WaitForChange(() => history.FindControl<Grid>("Browser")!.IsVisible);
        }
        finally { window.FindControl<Button>("AccountBack")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); }
        window.FindControl<Button>("RecentTab")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        var reopened = (HistoryPanel)host.Content!;
        await WaitForChange(() => reopened.FindControl<Grid>("Browser")!.IsVisible);
        Check(reopened.FindControl<ListBox>("Records")!.Items.Count == 3, "Account tab resumes without asking again");
        reopened.FindControl<Button>("LockButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        window.FindControl<Button>("AccountBack")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        window.FindControl<Button>("RecentTab")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(!vault.IsUnlocked && !((HistoryPanel)host.Content!).FindControl<Grid>("Browser")!.IsVisible, "Manual lock survives navigation");
        window.FindControl<Button>("AccountBack")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        void Click(string name) => history.FindControl<Button>(name)!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Console.WriteLine($"Cross-platform verification: {checks} passed, 0 failed.");
        exitCode = 0;
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); }
    finally { window?.DisposeServices(); window?.Close(); stop.Cancel(); }
    void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); checks++; }
});
Dispatcher.UIThread.MainLoop(stop.Token);
return exitCode;

static async Task WaitForChange(Func<bool> test)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (!test()) await Task.Delay(25, timeout.Token);
}

static async Task Capture(Window window, string filename)
{
    await Task.Delay(120);
    window.UpdateLayout();
    using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Frame capture failed");
    string directory = Path.Combine(Environment.CurrentDirectory, "artifacts", "cross-platform-qa");
    Directory.CreateDirectory(directory);
    frame.Save(Path.Combine(directory, filename));
}
