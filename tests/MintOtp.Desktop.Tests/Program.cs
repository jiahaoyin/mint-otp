using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MintOtp;
using MintOtp.Services;
using MintOtp.Core;

internal static class Program
{
    private const string Secret = "JBSWY3DPEHPK3PXP";
    private static int _checks;
    private sealed class VaultClock : TimeProvider
    {
        public TimeSpan Offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--activate", var name])
        {
            using var secondary = new SingleInstanceService(Dispatcher.CurrentDispatcher, name);
            if (secondary.IsPrimary) return 2;
            secondary.RequestActivation();
            return 0;
        }

        AppLog.Initialize("windows-ui-test", Path.Combine(Environment.CurrentDirectory, "artifacts", "desktop-qa", "diagnostics"));
        var app = new App();
        app.InitializeComponent();
        var startup = typeof(App).GetMethod("App_Startup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        app.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), app, startup);
        // Use a dedicated test window, isolated preferences, and a unique instance channel.
        // No real clipboard contents or persisted user preferences are read or modified.
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        int result = 1;
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            MainWindow? window = null;
            try
            {
                var settings = new AppSettings { MonitorClipboard = false, AutoShow = false, CloseToTray = true };
                string folder = Path.Combine(Environment.CurrentDirectory, "artifacts", "vault-ui", Guid.NewGuid().ToString("N"));
                var store = (IUnlockTicketStore)typeof(MainWindow).Assembly.GetType("MintOtp.Services.PlatformUnlockStore")!
                    .GetMethod("Create")!.Invoke(null, [folder])!;
                var clock = new VaultClock();
                var vault = new HistoryVault(folder, store, clock);
                window = new MainWindow(settings, vault);
                app.MainWindow = window;
                window.Show();
                await Settle();
                Invoke(window, "ParseInput", $"demo@example.com-password-{Secret}-note", false);
                Check(Find<Button>(window, "OpenLogsButton").IsEnabled, "Settings expose the log folder action");
                Check(Find<Button>(window, "CheckUpdateButton").IsEnabled && !Find<Button>(window, "DownloadUpdateButton").IsEnabled,
                    "Update check is available and download requires a verified release");
                Check((string)Find<TextBlock>(window, "LogStatusText").ToolTip == AppLog.DirectoryPath, "Tooltip shows the actual log directory");
                Check(VisibleFields(window).Any(f => f.Value == "demo@example.com"), "Single dash record reaches desktop");
                Check(Find<Button>(window, "CodeDisplayButton").IsEnabled, "Code characters can be copied");
                Check(window.FindName("CopyCodeButton") is null && window.FindName("CopyRandomPasswordButton") is null, "Separate copy buttons removed");
                Check(Find<Button>(window, "CodeDisplayButton").Cursor == System.Windows.Input.Cursors.Hand &&
                    (string)Find<Button>(window, "CodeDisplayButton").ToolTip == "点击复制", "Code has pointer and hover hint");
                Check(VisibleFields(window).Any(f => f.Label == "密码" && f.Value == "password"), "Password is plaintext");
                Check(VisibleFields(window).Any(f => f.Label == "2FA 密钥" && f.Value == Secret), "Full secret is plaintext");
                Check(Find<StackPanel>(window, "FieldsList").Children.OfType<Grid>().Count() == 4, "Each extracted field has a row");
                var fieldTargets = Find<StackPanel>(window, "FieldsList").Children.OfType<Grid>()
                    .SelectMany(r => r.Children.OfType<StackPanel>()).SelectMany(r => r.Children.OfType<Button>()).ToArray();
                Check(fieldTargets.Length == 4 && fieldTargets.All(b => b.Tag is ParsedField && b.IsEnabled && b.Content is TextBlock),
                    "Each field copies by clicking its text");
                string firstPassword = Find<TextBlock>(window, "RandomPasswordValue").Text;
                Check(firstPassword.Length is >= 9 and <= 16 && firstPassword.All(RandomPasswordGenerator.Alphabet.Contains) &&
                    firstPassword.Any(RandomPasswordGenerator.Symbols.Contains), "2FA recognition generates 9-16 characters including symbols");
                Check(Find<Button>(window, "RandomPasswordDisplayButton").IsEnabled &&
                    Find<Button>(window, "RandomPasswordDisplayButton").Content == Find<TextBlock>(window, "RandomPasswordValue"),
                    "Random password characters independently copyable");
                Check(Find<Button>(window, "RandomPasswordDisplayButton").HorizontalContentAlignment == HorizontalAlignment.Center &&
                    Find<TextBlock>(window, "RandomPasswordValue").TextAlignment == TextAlignment.Center, "Password alignment centered");
                window.UpdateLayout();
                var passwordTarget = Find<Button>(window, "RandomPasswordDisplayButton");
                var passwordText = Find<TextBlock>(window, "RandomPasswordValue");
                var passwordBounds = passwordText.TransformToAncestor(passwordTarget).TransformBounds(new Rect(passwordText.RenderSize));
                Check(Math.Abs(passwordBounds.Left + passwordBounds.Width / 2 - passwordTarget.ActualWidth / 2) <= 1,
                    "Rendered password midpoint matches hit area midpoint");
                Invoke(window, "UpdateCode");
                Check(Find<TextBlock>(window, "RandomPasswordValue").Text == firstPassword, "OTP timer does not regenerate password");
                Invoke(window, "ParseInput", "123456", true);
                Check(Find<TextBlock>(window, "RandomPasswordValue").Text == firstPassword &&
                    Find<TextBlock>(window, "MiniSecretLabel").Text == "JBSW … 3PXP", "Plain numbers do not overwrite active code/password");
                Invoke(window, "ParseInput", "您的验证码：123456", true);
                Check(Find<TextBlock>(window, "RandomPasswordValue").Text == firstPassword, "SMS-style code ignored");
                Capture(window, "plaintext-fields.png");
                var fieldSnapshot = VisibleFields(window).Select(f => f.Value).ToArray();
                window.Hide();
                window.RestoreWindow();
                await Settle();
                Check(fieldSnapshot.SequenceEqual(VisibleFields(window).Select(f => f.Value)), "Restoring never masks plaintext");

                Invoke(window, "ParseInput", $"hello@example.com-Pass!2026--字符A---{Secret}----backup@example.com-----字符B", false);
                await Settle();
                Check(VisibleFields(window).Count == 6, "Mixed dash input dynamically renders six fields");
                Check(VisibleFields(window).Count(f => f.Label.StartsWith("邮箱")) == 2, "Both email addresses are extracted");
                Check(VisibleFields(window).Any(f => f.Value == "字符A") && VisibleFields(window).Any(f => f.Value == "字符B"), "No extra character field is dropped");
                Capture(window, "mixed-fields.png");
                Invoke(window, "ParseInput", Secret, false);
                Check(VisibleFields(window).Count == 1 && VisibleFields(window)[0].Value == Secret, "Standalone key replaces all stale rows");
                Check(Find<Button>(window, "RandomPasswordDisplayButton").IsEnabled &&
                    Find<TextBlock>(window, "RandomPasswordValue").Text.Length is >= 9 and <= 16, "Bare key automatically generates password");
                string barePassword = Find<TextBlock>(window, "RandomPasswordValue").Text;
                Invoke(window, "ParseInput", Secret, false);
                Check(Find<TextBlock>(window, "RandomPasswordValue").Text != barePassword, "New recognition regenerates password");
                Invoke(window, "RegeneratePassword_Click", window, new RoutedEventArgs());
                Check(Find<TextBlock>(window, "RandomPasswordValue").Text.Length is >= 9 and <= 16, "Manual regenerate works");
                Invoke(window, "ParseInput", "hello@example.com-Pass!2026", true);
                Check(!Find<Button>(window, "RandomPasswordDisplayButton").IsEnabled &&
                    !Find<Button>(window, "CodeDisplayButton").IsEnabled, "Email/password without 2FA generates neither password nor code");
                Invoke(window, "ParseInput", $"a@example.com-first-{Secret}\nb@example.com-second-{Secret}", false);
                string batchPassword = Find<TextBlock>(window, "RandomPasswordValue").Text;
                var batchButtons = Find<StackPanel>(window, "AccountList").Children.OfType<Button>().ToArray();
                batchButtons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                string otherPassword = Find<TextBlock>(window, "RandomPasswordValue").Text;
                Check(otherPassword != batchPassword && otherPassword.Length is >= 9 and <= 16, "Batch accounts have independent random passwords");
                Find<StackPanel>(window, "AccountList").Children.OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(Find<TextBlock>(window, "RandomPasswordValue").Text == batchPassword, "Switching back retains account password");
                Invoke(window, "ParseInput", $"hello@example.com-Pass!-{Secret}-" + new string('中', 200), false);
                await Settle();
                var longRow = Find<StackPanel>(window, "FieldsList").Children.OfType<Grid>().Last();
                var longText = (TextBlock)longRow.Children.OfType<StackPanel>().Single().Children.OfType<Button>().Single().Content;
                Check(longText.Text.Length == 200 && longText.TextWrapping == TextWrapping.Wrap && longText.TextTrimming == TextTrimming.None, "Long contents wrap without truncation");
                Invoke(window, "ParseInput", $"demo@example.com-password-{Secret}-note", false);
                string heldPassword = Find<TextBlock>(window, "RandomPasswordValue").Text;
                Capture(window, "random-password.png");

                string channel = "MintOtp.Test." + Guid.NewGuid().ToString("N");
                using (var primary = new SingleInstanceService(app.Dispatcher, channel))
                {
                    Check(primary.IsPrimary, "First process owns instance");
                    primary.Listen(window.RestoreWindow);
                    for (int i = 0; i < 12; i++)
                    {
                        window.Close();
                        Check(!window.IsVisible, "Close hides to tray " + i);
                        await ActivateFromChild(channel);
                        await Settle();
                        Check(window.IsVisible && window.Visibility == Visibility.Visible, "Relaunch restores WPF visibility " + i);
                        Check(window.WindowState != WindowState.Minimized && Find<Button>(window, "CodeDisplayButton").IsVisible, "Restored code remains interactive " + i);
                    }
                    window.WindowState = WindowState.Minimized;
                    await ActivateFromChild(channel);
                    await Settle();
                    Check(window.WindowState == WindowState.Normal && window.IsVisible, "Relaunch restores minimized window");
                    Check(Find<TextBlock>(window, "RandomPasswordValue").Text == heldPassword, "Close/reopen keeps generated password stable");

                    settings.CompactMode = true;
                    Invoke(window, "ApplyCompact", true);
                    await Settle();
                    Check(window.Width == 304 && window.Height == 156, "Mini fits both values");
                    Check(Find<TextBlock>(window, "MiniSecretLabel").Text == "JBSW … 3PXP", "Mini shows secret head and tail");
                    Check(Find<Grid>(window, "MiniPanel").IsVisible && !Find<ScrollViewer>(window, "MainScroll").IsVisible, "Mini excludes full panel");
                    Check(Find<Button>(window, "MiniCopyButton").IsEnabled, "Mini copy is enabled");
                    Check(Find<Button>(window, "MiniPasswordButton").IsEnabled &&
                        Find<TextBlock>(window, "MiniPasswordValue").Text == heldPassword, "Mini shows the same copyable password");
                    var miniPanel = Find<Grid>(window, "MiniPanel");
                    var miniCode = Find<Button>(window, "MiniCopyButton");
                    var miniPassword = Find<Button>(window, "MiniPasswordButton");
                    Rect codeBounds = miniCode.TransformToAncestor(miniPanel).TransformBounds(new Rect(miniCode.RenderSize));
                    Rect passwordRowBounds = miniPassword.TransformToAncestor(miniPanel).TransformBounds(new Rect(miniPassword.RenderSize));
                    Check(Math.Abs(codeBounds.Left - passwordRowBounds.Left) <= 1 &&
                        Math.Abs(codeBounds.Right - passwordRowBounds.Right) <= 1 &&
                        codeBounds.Bottom <= passwordRowBounds.Top, "Mini copy targets align and do not overlap");
                    AssertInside(Find<TextBlock>(window, "MiniPasswordValue"), miniPanel);
                    Capture(window, "mini-six-digits.png");
                    Check(!Find<Button>(window, "MiniExpand").IsVisible, "Mini hides credentials by default");
                    var allowCredentials = Find<CheckBox>(window, "SettingMiniAccount");
                    allowCredentials.IsChecked = true;
                    allowCredentials.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Check(settings.MiniAccountEnabled, "Settings checkbox enables mini credentials");
                    Invoke(window, "ParseInput", "first@example.com----DemoOne!----JBSWY3DPEHPK3PXP\nnext@example.com----DemoTwo!----JBSWY3DPEHPK3PXP", false);
                    string generated = Find<TextBlock>(window, "MiniPasswordValue").Text!;
                    Find<Button>(window, "MiniExpand").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Settle();
                    Check(window.Height == 242 && Find<TextBlock>(window, "MiniAccountText").Text == "first@example.com" &&
                        Find<TextBlock>(window, "MiniOriginalPasswordText").Text == "DemoOne!" && Find<TextBlock>(window, "MiniPasswordValue").Text == generated,
                        "Expanding adds the first original login below the unchanged random password");
                    Capture(window, "mini-expanded.png");
                    Find<Button>(window, "MiniExpand").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(window.Height == 156 && string.IsNullOrEmpty(Find<TextBlock>(window, "MiniOriginalPasswordText").Text), "Collapse clears original password");
                    window.Close();
                    await ActivateFromChild(channel);
                    await Settle();
                    Check(window.IsVisible && Find<Grid>(window, "MiniPanel").IsVisible, "Mini restores after close and relaunch");
                    Invoke(window, "ParseInput", $"otpauth://totp/demo?secret={Secret}&digits=8", false);
                    await Settle();
                    Check(Find<TextBlock>(window, "MiniCodeDisplay").Text.Replace(" ", "").Length == 8, "Eight digit mini code");
                    Check(Find<TextBlock>(window, "MiniPasswordValue").Text != heldPassword, "New mini recognition refreshes password");
                    AssertInside(Find<TextBlock>(window, "MiniCodeDisplay"), Find<Grid>(window, "MiniPanel"));
                    Capture(window, "mini-eight-digits.png");

                    Invoke(window, "ParseInput", "unrelated---password---invalid", true);
                    Check(Find<TextBlock>(window, "MiniSecretLabel").Text == "JBSW … 3PXP", "Invalid automatic input keeps active secret");
                    Invoke(window, "Clear_Click", window, new RoutedEventArgs());
                    Check(!Find<Button>(window, "MiniCopyButton").IsEnabled && Find<TextBlock>(window, "MiniSecretLabel").Text == "等待 2FA 密钥", "Clear resets mini");
                    Check(Find<StackPanel>(window, "FieldsList").Children.Count == 0, "Clear removes all plaintext rows");
                    Check(!Find<Button>(window, "RandomPasswordDisplayButton").IsEnabled, "Clear also removes generated password");
                    Check(!Find<Button>(window, "MiniPasswordButton").IsEnabled &&
                        Find<TextBlock>(window, "MiniPasswordValue").Text == "—", "Mini removes the old password on clear");
                    Capture(window, "mini-empty.png");
                    settings.CompactMode = false;
                    Invoke(window, "ApplyCompact", false);
                    await Settle();
                    Check(window.Width >= 400 && Find<ScrollViewer>(window, "MainScroll").IsVisible, "Expanded dimensions restored");
                    Capture(window, "expanded.png");
                }
                using (var next = new SingleInstanceService(app.Dispatcher, channel))
                    Check(next.IsPrimary, "Exit releases instance ownership");

                string earlyChannel = "MintOtp.Test.Early." + Guid.NewGuid().ToString("N");
                using (var primary = new SingleInstanceService(app.Dispatcher, earlyChannel))
                {
                    window.Close();
                    await ActivateFromChild(earlyChannel);
                    primary.Listen(window.RestoreWindow);
                    await Settle();
                    Check(window.IsVisible, "Activation during startup is not lost");
                }
                Invoke(window, "Settings_Click", window, new RoutedEventArgs());
                await Settle();
                Check(Find<TextBlock>(window, "LogStatusText").Text == "日志可读写 · 更新后保留", "Log archive write status is visible");
                Find<Button>(window, "DownloadUpdateButton").BringIntoView();
                await Settle();
                Capture(window, "settings-logs.png");
                string diagnostics = string.Join("\n", Directory.GetFiles(AppLog.ArchiveDirectory, "*.log").Select(File.ReadAllText));
                Check(diagnostics.Contains("app.started") && !diagnostics.Contains("app.startup_failed"), "Native window reaches startup completion");
                Check(diagnostics.Contains("input.parse_completed") && diagnostics.Contains("window.restoring"), "Normal UI operations produce persistent diagnostic records");
                Check(!diagnostics.Contains(Secret) && !diagnostics.Contains("demo@example.com") && !diagnostics.Contains(heldPassword), "Diagnostics omit account, 2FA and generated password values");
                await VerifyHistory(window, vault, folder, store, clock);
                Check(store.Load() is null, "Manual lock clears Windows protected storage");
                Console.WriteLine($"Desktop verification: {_checks} passed, 0 failed.");
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally
            {
                if (window is not null) Invoke(window, "ExitApplication");
                app.Shutdown();
                app.Dispatcher.InvokeShutdown();
            }
        }));
        // Start the dispatcher without running App's production startup handler.
        Dispatcher.Run();
        return result;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        _checks++;
    }
    private static T Find<T>(FrameworkElement window, string name) where T : FrameworkElement => (T)window.FindName(name);

    private static async Task VerifyHistory(MainWindow owner, HistoryVault vault, string folderForTest, IUnlockTicketStore storeForTest, VaultClock clock)
    {
        const string passphrase = "Demo vault test phrase";
        var copied = "";
        Invoke(owner, "Clear_Click", owner, new RoutedEventArgs());
        Invoke(owner, "ParseInput", "first@example.com-DemoOne!", true);
        Invoke(owner, "ParseInput", "next@example.com-DemoTwo!", false);
        Invoke(owner, "ParseInput", "first@example.com-DemoOne!", true);
        Invoke(owner, "ParseInput", "first@example.com-DemoOne!", true);
        Check((string)Find<Button>(owner, "RecentTab").Content == "账号 · 2", "Recent count deduplicates separate copies");
        var inspect = owner.Dispatcher.InvokeAsync(() =>
        {
            Check(owner.OwnedWindows.Count == 0, "No owned account windows");
            var dialog = (HistoryPanel)Find<ContentControl>(owner, "AccountHost").Content;
            try
            {
                var list = Find<ListBox>(dialog, "Records");
                Check(list.Items.Count == 2 && ((HistoryRecord)list.Items[0]).Account == "first@example.com", "Account tab promotes repeated copies");
                list.SelectedIndex = 1;
                Capture(owner, "recent-accounts.png");
                Find<Button>(dialog, "RestoreButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally { if (dialog.IsVisible) Invoke(owner, "CloseAccountPage"); }
        }, DispatcherPriority.ApplicationIdle);
        Find<Button>(owner, "RecentTab").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await inspect;
        Check(VisibleFields(owner).Any(f => f.Value == "DemoTwo!"), "Opening a recent account restores its fields");
        var recent = (RecentAccounts)typeof(MainWindow).GetField("_recent", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(owner)!;
        Check(recent.Items[0].Account == "first@example.com", "Viewing a record does not promote it");
        var history = new HistoryPanel(vault, value => { copied = value; return Task.FromResult(true); }, recent, true);
        var host = Find<ContentControl>(owner, "AccountHost");
        Invoke(owner, "OpenHistory", true);
        host.Content = history;
        try
        {
            await Settle();
            Click("SaveRecentButton");
            Capture(owner, "history-setup.png");
            Find<PasswordBox>(history, "PasswordInput").Password = passphrase;
            Find<PasswordBox>(history, "NewPassword").Password = passphrase;
            Click("Submit");
            await WaitForChange(() => Find<Grid>(history, "Browser").IsVisible);
            Check(Find<ListBox>(history, "Records").Items.Count == 2 && recent.Items.Length == 0, "Enabling storage transfers session rows to the encrypted vault");
            Click("LockButton");
            Invoke(owner, "ParseInput", $"vault@example.com----DemoHistory!----{Secret}", true);
            Find<PasswordBox>(history, "PasswordInput").Password = "Incorrect demo phrase";
            Click("Submit");
            await WaitForChange(() => Find<Button>(history, "Submit").IsEnabled);
            Check(!Find<Grid>(history, "Browser").IsVisible, "Wrong password cannot show history");
            Find<PasswordBox>(history, "PasswordInput").Password = passphrase;
            Click("Submit");
            await WaitForChange(() => Find<Grid>(history, "Browser").IsVisible);
            var search = Find<TextBox>(history, "SearchInput");
            var records = Find<ListBox>(history, "Records");
            Check(records.Items.Count == 3 && ((HistoryRecord)records.Items[0]).Account == "vault@example.com", "Locked capture precedes imported records");
            search.Text = "no such record";
            Check(records.Items.Count == 0, "History search filters nonmatches");
            var selectionTime = DateTimeOffset.UtcNow;
            search.Text = Secret;
            Check(records.Items.Count == 1, "Full secret is searchable in history");
            var selectedRecord = (HistoryRecord)records.SelectedItem!;
            Check(Find<TextBlock>(history, "RecordPassword").Text == selectedRecord.GeneratedPassword && selectedRecord.GeneratedPassword is not null, "Random password follows selection");
            var otp = selectedRecord.Restore()!.Otp!;
            var assertionTime = DateTimeOffset.UtcNow;
            string? displayedCode = Find<TextBlock>(history, "LiveValue").Text;
            // The UI may render on the preceding TOTP interval while the test awaits layout.
            Check(displayedCode == Totp.Generate(otp, assertionTime) ||
                displayedCode == Totp.Generate(otp, selectionTime), "Selected account shows a live code");
            Click("RandomCopy");
            Check(copied == selectedRecord.GeneratedPassword, "Selected random password copies");
            Click("LiveCode");
            Check(copied == Find<TextBlock>(history, "LiveValue").Text, "Live OTP copies");
            var copy = Find<StackPanel>(history, "DetailFields").Children.OfType<Button>()
                .Single(button => ((TextBlock)button.Content).Text == "DemoHistory!");
            copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(copied == "DemoHistory!", "History copy returns original field value");
            search.Text = "vault@example.com";
            await Settle();
            Capture(owner, "history-search.png");
            Click("ChangeButton");
            Find<PasswordBox>(history, "PasswordInput").Password = passphrase;
            Find<PasswordBox>(history, "NewPassword").Password = Find<PasswordBox>(history, "ConfirmPassword").Password = "492870";
            Find<CheckBox>(history, "EnableRecovery").IsChecked = true;
            Find<CheckBox>(history, "EnableRecovery").RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Find<TextBox>(history, "RecoveryEmail").Text = "demo@example.com";
            string recovery = Find<TextBox>(history, "IssuedCode").Text;
            Find<CheckBox>(history, "SavedCode").IsChecked = true;
            Click("Submit");
            await WaitForChange(() => Find<Grid>(history, "Browser").IsVisible);
            Check(vault.HasRecovery && recovery.Length == 32, "Existing vault can enroll recovery with a six-digit password");
            Click("LockButton");
            Click("Forgot");
            Find<TextBox>(history, "RecoveryEmail").Text = "demo@example.com";
            Find<PasswordBox>(history, "RecoveryCode").Password = recovery;
            Find<PasswordBox>(history, "NewPassword").Password = Find<PasswordBox>(history, "ConfirmPassword").Password = "837294";
            Click("Submit");
            await WaitForChange(() => Find<Grid>(history, "Browser").IsVisible);
            using var resumed = new HistoryVault(folderForTest, storeForTest).Resume();
            Check(resumed?.Read().Records.Length == 3, "Windows protected storage resumes in a fresh vault");
            Check(records.Items.Count == 3 && Find<TextBlock>(history, "RecordPassword").Text == selectedRecord.GeneratedPassword,
                "Reset keeps the selected account password and all records");
            Click("LockButton");
            Check(records.Items.Count == 0 && search.Text.Length == 0, "Lock clears history controls");
            Find<PasswordBox>(history, "PasswordInput").Password = "837294";
            Click("Submit");
            await WaitForChange(() => Find<Grid>(history, "Browser").IsVisible);
        }
        finally { Invoke(owner, "CloseAccountPage"); }
        Find<Button>(owner, "RecentTab").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var reopened = (HistoryPanel)host.Content!;
        await WaitForChange(() => Find<Grid>(reopened, "Browser").IsVisible);
        Check(Find<ListBox>(reopened, "Records").Items.Count == 3, "Account tab resumes without asking again");
        clock.Offset = TimeSpan.FromHours(23.99);
        Check(vault.IsUnlocked && Find<Grid>(reopened, "Browser").IsVisible, "History remains visible before 24 hours");
        clock.Offset = TimeSpan.FromHours(24);
        await WaitForChange(() => !Find<Grid>(reopened, "Browser").IsVisible);
        Check(!vault.IsUnlocked && storeForTest.Load() is null && Find<ListBox>(reopened, "Records").Items.Count == 0,
            "Open account page clears details and protected ticket at 24 hours");
        Find<PasswordBox>(reopened, "PasswordInput").Password = "837294";
        Find<Button>(reopened, "Submit").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitForChange(() => Find<Grid>(reopened, "Browser").IsVisible);
        Find<Button>(reopened, "LockButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Find<Button>(owner, "AccountBack").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Find<Button>(owner, "RecentTab").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!vault.IsUnlocked && !Find<Grid>(((HistoryPanel)host.Content!), "Browser").IsVisible, "Manual lock survives navigation");
        Find<Button>(owner, "AccountBack").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Click(string name) => Find<Button>(history, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task WaitForChange(Func<bool> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!test()) await Task.Delay(25, timeout.Token);
    }
    private static IReadOnlyList<ParsedField> VisibleFields(MainWindow window) =>
        Find<StackPanel>(window, "FieldsList").Children.OfType<Grid>().Select(g => (ParsedField)g.DataContext).ToArray();
    private static void Invoke(MainWindow window, string name, params object[] args) =>
        typeof(MainWindow).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, args);
    private static async Task Settle()
    {
        await Task.Delay(100);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    private static async Task ActivateFromChild(string channel)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--activate"); start.ArgumentList.Add(channel);
        using var child = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await child.WaitForExitAsync(timeout.Token);
        Check(child.ExitCode == 0, "Secondary process signals primary and exits");
    }
    private static void AssertInside(FrameworkElement element, FrameworkElement parent)
    {
        var position = element.TransformToAncestor(parent).Transform(new Point(0, 0));
        Check(position.X >= 0 && position.Y >= 0 && position.X + element.ActualWidth <= parent.ActualWidth + 1 && position.Y + element.ActualHeight <= parent.ActualHeight + 1, "Mini digits fit without clipping");
    }
    private static void Capture(FrameworkElement window, string name)
    {
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        string directory = Path.Combine(Environment.CurrentDirectory, "artifacts", "desktop-qa");
        Directory.CreateDirectory(directory);
        using var output = File.Create(Path.Combine(directory, name)); encoder.Save(output);
    }
}
