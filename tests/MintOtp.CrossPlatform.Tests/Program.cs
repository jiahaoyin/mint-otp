using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using MintOtp.Desktop;
using MintOtp.Services;

AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia().SetupWithoutStarting();
int checks = 0, exitCode = 1;
using var stop = new CancellationTokenSource();
Dispatcher.UIThread.Post(async () =>
{
    MainWindow? window = null;
    try
    {
        var settings = new AppSettings { MonitorClipboard = false, AutoShow = false, CloseToTray = true };
        window = new MainWindow(settings);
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
        Console.WriteLine($"Cross-platform verification: {checks} passed, 0 failed.");
        exitCode = 0;
    }
    catch (Exception ex) { Console.Error.WriteLine(ex); }
    finally { window?.DisposeServices(); window?.Close(); stop.Cancel(); }
    void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); checks++; }
});
Dispatcher.UIThread.MainLoop(stop.Token);
return exitCode;

static async Task Capture(MainWindow window, string filename)
{
    await Task.Delay(120);
    window.UpdateLayout();
    using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Frame capture failed");
    string directory = Path.Combine(Environment.CurrentDirectory, "artifacts", "cross-platform-qa");
    Directory.CreateDirectory(directory);
    frame.Save(Path.Combine(directory, filename));
}
