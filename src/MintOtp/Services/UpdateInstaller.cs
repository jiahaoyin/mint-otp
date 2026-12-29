using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MintOtp.Services;

internal sealed record SignedPackage(UpdateInfo Update, string Signature)
{
    // SubjectPublicKeyInfo only. The signing key is held outside the source tree.
    private const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEm6vKmmRiGx2eeEn9mcZfSxX6oEF3W4Tf4MYujNP69/iY8XGf8TCJK5cZhSKlB/+r4tMxzcstgH4XpMDIuHmgLQ==";

    internal void Verify(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length != Update.Size) throw new InvalidDataException("Unexpected package size.");
        string digest = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (!string.Equals(digest, Update.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("Package digest mismatch.");
        VerifySignature();
    }

    internal void VerifySignature()
    {
        string digest = Update.Sha256.ToLowerInvariant();
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
        var message = Encoding.UTF8.GetBytes(Update.AssetName + "\n" + digest);
        if (!verifier.VerifyData(message, Convert.FromBase64String(Signature), HashAlgorithmName.SHA256))
            throw new CryptographicException("Invalid release signature.");
    }
}

/// <summary>Run the installed build as a supervisor until the replacement UI is responsive.</summary>
internal static class UpdateInstaller
{
    private const string Apply = "--mint-apply";
    private const string Probe = "--mint-health=";
    private const string Recovery = "--mint-recovered";
    private static readonly bool Mac = OperatingSystem.IsMacOS();
    private static string Executable => Environment.ProcessPath ?? throw new InvalidOperationException();
    private static string ExecutableAt(string target) => Mac ? Path.Combine(target, "Contents", "MacOS", "Mint") : target;
    private static string Bundle(string executable) => Mac ? Path.GetFullPath(Path.Combine(executable, "../../..")) : executable;
    private static string Receipt(string id) => Path.Combine(Path.GetTempPath(), "mint-ready-" + id);
    private sealed record Request(int ParentId, SignedPackage Package);
    internal static bool Recovered => Array.IndexOf(Environment.GetCommandLineArgs(), Recovery) >= 0;

    // Only the running desktop can hand off a package. Never accept install or backup paths from a release.
    internal static async Task PrepareAsync(SignedPackage package, Func<bool> confirm)
    {
        string target = Bundle(Executable);
        if (!Mac && !string.IsNullOrEmpty(typeof(UpdateInstaller).Assembly.Location))
            throw new InvalidOperationException("A single-file portable build is required.");
        string helper = Executable;
        if (!Mac)
        {
            var temp = Directory.CreateTempSubdirectory("mint-runner-");
            helper = Path.Combine(temp.FullName, "MintUpdater.exe");
            File.Copy(Executable, helper);
        }
        using var process = Process.Start(new ProcessStartInfo(helper)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(target)!,
            ArgumentList = { Apply }
        }) ?? throw new IOException("Updater did not start.");
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new Request(Environment.ProcessId, package)));
            await process.StandardInput.FlushAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            string? answer = await process.StandardOutput.ReadLineAsync(timeout.Token);
            if (answer != "ready") throw new IOException("Cannot stage update.");
            if (!confirm()) throw new OperationCanceledException();
            await process.StandardInput.WriteLineAsync("install");
            await process.StandardInput.FlushAsync();
        }
        finally { process.StandardInput.Close(); }
    }

    internal static bool IsWorker(string[] args) => args.Length == 1 && args[0] == Apply;

    internal static int RunWorker()
    {
        AppLog.Initialize("updater");
        try
        {
            var request = JsonSerializer.Deserialize<Request>(Console.ReadLine() ?? "") ?? throw new InvalidDataException();
            using var parent = Process.GetProcessById(request.ParentId);
            string target = Mac ? Bundle(Executable) : parent.MainModule!.FileName;
            if (Mac)
            {
                if (Path.GetFileName(target) != "Mint.app" || !File.Exists(Path.Combine(target, "Contents", "Info.plist")))
                    throw new InvalidDataException("Install Mint.app in Applications first.");
            }
            else if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !Identical(target, Executable))
                throw new InvalidDataException("Unexpected update parent.");

            var service = new UpdateService();
            var package = request.Package;
            service.Validate(package.Update);
            string folder = Path.GetDirectoryName(target)!;
            if (File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Linked install.");
            string staging = Path.Combine(folder, ".mint-update-" + Guid.NewGuid().ToString("N"));
            if (OperatingSystem.IsMacOS())
                Directory.CreateDirectory(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            else Directory.CreateDirectory(staging);
            string input = service.DownloadPath(package.Update);
            string staged = Path.Combine(staging, Mac ? "Mint.app" : "candidate.exe");
            if (Mac)
            {
                string image = Path.Combine(staging, "release.dmg");
                File.Copy(input, image);
                try { package.Verify(image); StageMac(image, staged, package.Update.Version); }
                finally { File.Delete(image); }
            }
            else
            {
                File.Copy(input, staged);
                package.Verify(staged);
            }

            Console.WriteLine("ready");
            Console.Out.Flush();
            if (Console.ReadLine() != "install" || !parent.WaitForExit(45000)) return 2;
            return Install(target, staged, package.Update.Version);
        }
        catch (Exception error)
        {
            AppLog.Write("update.prepare_failed", error: error);
            return 1;
        }
    }

    private static bool Identical(string first, string second)
    {
        using var a = File.OpenRead(first);
        using var b = File.OpenRead(second);
        return SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b));
    }

    private static void StageMac(string image, string destination, Version version)
    {
        string mount = Directory.CreateTempSubdirectory("mint-dmg-").FullName;
        Run("/usr/bin/hdiutil", "attach", "-readonly", "-nobrowse", "-noautoopen", "-mountpoint", mount, image);
        try
        {
            string bundle = Path.Combine(mount, "Mint.app");
            if (new DirectoryInfo(bundle).LinkTarget != null) throw new InvalidDataException();
            Run("/usr/bin/ditto", bundle, destination);
        }
        finally
        {
            Run("/usr/bin/hdiutil", "detach", mount);
            Directory.Delete(mount);
        }
        Run("/usr/bin/codesign", "--verify", "--strict", "--deep", destination);
        string plist = Path.Combine(destination, "Contents", "Info.plist");
        if (Run("/usr/libexec/PlistBuddy", "-c", "Print CFBundleIdentifier", plist) != "app.mintotp.desktop" ||
            Run("/usr/libexec/PlistBuddy", "-c", "Print CFBundleVersion", plist) != version.ToString())
            throw new InvalidDataException("Invalid Mac app metadata.");
    }

    private static string Run(string tool, params string[] arguments)
    {
        var start = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException();
        string result = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException("Mac package operation failed.");
        return result.Trim();
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int SwapBundles(string from, string to, uint flags);

    private static void Swap(string target, string replacement, string backup)
    {
        if (Mac)
        {
            const uint RenameSwap = 2;
            if (SwapBundles(target, replacement, RenameSwap) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        else File.Replace(replacement, target, backup);
    }

    private static int Install(string target, string staged, Version version)
    {
        string backup = Mac ? staged : Path.Combine(Path.GetDirectoryName(staged)!, "previous.exe");
        bool swapped = false;
        try
        {
            Swap(target, staged, backup);
            swapped = true;
            if (StartAndConfirm(target, version))
            {
                AppLog.Write("update.installed", new { version = version.ToString() });
                return 0;
            }
        }
        catch (Exception error) { AppLog.Write("update.install_failed", error: error); }

        // Both swaps stay on the original volume. The vault and preferences are never moved.
        if (swapped)
        {
            // The executable can remain briefly locked while the OS tears down a failed startup.
            for (int attempt = 0; ; attempt++)
            {
                try { Swap(target, backup, staged); break; }
                catch (Exception error) when (attempt < 9 && error is IOException or UnauthorizedAccessException or Win32Exception)
                { Thread.Sleep(350); }
            }
        }
        AppLog.Write("update.rolled_back", new { swapped });
        using var restored = Launch(target, Recovery);
        return 3;
    }

    private static Process Launch(string target, string argument) =>
        Process.Start(new ProcessStartInfo(ExecutableAt(target))
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(target)!,
            ArgumentList = { argument }
        }) ?? throw new IOException("Mint failed to restart.");

    private static bool StartAndConfirm(string target, Version version)
    {
        string nonce = Guid.NewGuid().ToString("N");
        string receipt = Receipt(nonce);
        using var child = Launch(target, Probe + nonce);
        bool confirmed = false;
        try
        {
            long started = Stopwatch.GetTimestamp();
            while (!child.WaitForExit(250) && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(45))
            {
                if (!File.Exists(receipt)) continue;
                if (File.ReadAllText(receipt) == $"{child.Id}:{version}" && !child.WaitForExit(3500))
                {
                    confirmed = true;
                    return true;
                }
                break;
            }
            return false;
        }
        finally
        {
            try { File.Delete(receipt); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { AppLog.Write("update.receipt_cleanup_failed", error: error); }
            if (!child.HasExited && !confirmed)
            {
                try { child.Kill(); }
                catch (InvalidOperationException) when (child.HasExited) { }
                child.WaitForExit(10000);
            }
        }
    }

    // Invoked from a second UI dispatcher turn after the main window has loaded.
    internal static void SignalReady()
    {
        foreach (string arg in Environment.GetCommandLineArgs())
        {
            if (!arg.StartsWith(Probe, StringComparison.Ordinal) || !Guid.TryParseExact(arg[Probe.Length..], "N", out var nonce))
                continue;
            try
            {
                string ready = Receipt(nonce.ToString("N"));
                string pending = ready + ".pending";
                using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(file))
                    writer.Write($"{Environment.ProcessId}:{typeof(UpdateInstaller).Assembly.GetName().Version!.ToString(3)}");
                File.Move(pending, ready);
            }
            catch (Exception error) { AppLog.Write("update.health_failed", error: error); }
        }
    }
}
