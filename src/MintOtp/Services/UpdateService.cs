using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace MintOtp.Services;

public sealed record UpdateInfo(string Tag, Version Version, string AssetName, string DownloadUrl, long Size, string Sha256);

/// <summary>Shared by both settings panels. A failed update must not interrupt OTP use.</summary>
public sealed class UpdateController(UpdateService service, Action<string, bool, bool> display)
{
    private UpdateInfo? _available;
    private SignedPackage? _package;
    private bool _busy;
    private (int Revision, string? Risk)? _confirmed;
    private CancellationTokenSource? _reminder;
    public bool CanInstall => _package is not null;
    public bool CanDefer => _available is not null && !_busy;

    public async Task CheckAsync(bool manual = false)
    {
        if (_busy) return;
        _busy = true;
        _available = null;
        _package = null;
        _confirmed = null;
        _reminder?.Cancel();
        display("正在检查 GitHub Release…", false, false);
        string status;
        try
        {
            _available = await Task.Run(() => service.CheckAsync());
            if (_available is { } update)
            {
                AppLog.Write("update.available", new { update.Tag, update.AssetName, update.Size });
                if (!manual && service.RemainingDelay(update) is { } delay)
                {
                    _available = null;
                    Schedule(delay);
                    status = $"已推迟 {update.Tag} 的提醒，可随时手动检查。";
                }
                else
                {
                    _package = await Task.Run(() => service.CachedPackage(update));
                    status = _package is null ? $"发现 {update.Tag} · {update.Size / 1024d / 1024d:0.0} MB"
                        : $"已校验 {update.Tag}，可以安装。";
                }
            }
            else
            {
                status = $"已是最新版本 · {service.CurrentVersion}";
                AppLog.Write("update.current", new { manual });
            }
        }
        catch (Exception error)
        {
            _available = null;
            AppLog.Write("update.check_failed", new { manual }, error);
            status = error is PlatformNotSupportedException ? "当前平台不支持在线更新" :
                manual ? "检查失败，请稍后重试" : "暂时无法检查更新";
        }
        finally { _busy = false; }
        display(status, true, _available is not null);
    }

    public async Task DownloadAsync()
    {
        if (_busy || _available is not { } update || _package is not null) return;
        _busy = true;
        display("正在下载并校验更新…", false, false);
        string status;
        try
        {
            _package = await Task.Run(() => service.DownloadSignedAsync(update));
            status = $"{update.Tag} 已校验。安装会退出并重新启动 Mint。";
        }
        catch (Exception error)
        {
            AppLog.Write("update.download_failed", error: error);
            status = error switch
            {
                InvalidDataException or CryptographicException or FormatException => "更新包或发布签名校验未通过，请重新检查更新",
                UnauthorizedAccessException or IOException => "保存失败，请检查下载目录权限和可用空间",
                _ => "下载失败，请检查网络后重试"
            };
        }
        finally { _busy = false; }
        display(status, true, true);
    }

    public async Task InstallAsync(Func<string?> warning, Func<int> revision, Action exit)
    {
        if (_busy || _package is not { } package) return;
        int initial = revision();
        string? risk = warning();
        if (risk != null && _confirmed != (initial, risk))
        {
            _confirmed = (initial, risk);
            display(risk + "。请先保存，确认放弃请再点「安装并重启」。", true, true);
            return;
        }
        _busy = true;
        display("正在准备安装，校验完成后自动重启…", false, false);
        try
        {
            await UpdateInstaller.PrepareAsync(package, () => revision() == initial && warning() == risk);
            exit();
        }
        catch (Exception error)
        {
            _busy = false;
            _confirmed = null;
            AppLog.Write("update.handoff_failed", error: error);
            display(error is OperationCanceledException ? "当前资料有变化，请确认后重新安装。" :
                OperatingSystem.IsMacOS() ? "准备失败，请将 Mint.app 放到可写的应用程序目录，再检查安装包。" :
                "准备失败，请检查安装包、应用目录写入权限和可用空间。", true, true);
        }
    }

    public void RemindLater()
    {
        if (_busy || _available is not { } update) return;
        var delay = TimeSpan.FromHours(24);
        bool saved = service.Defer(update, delay);
        _available = null;
        _confirmed = null;
        Schedule(delay);
        display(saved ? "24 小时后提醒。手动检查可提前继续。" : "本次运行已推迟提醒。", true, false);
    }

    private async void Schedule(TimeSpan delay)
    {
        _reminder?.Cancel();
        using var timer = _reminder = new CancellationTokenSource();
        try
        {
            await Task.Delay(delay, timer.Token);
            await CheckAsync();
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested) { }
        finally { if (_reminder == timer) _reminder = null; }
    }
}

/// <summary>Read the public release feed. Download only on request, without launching the file.</summary>
public sealed class UpdateService
{
    public const string Repository = "jiahaoyin/mint-otp";
    private const long MaxDownloadBytes = 250L * 1024 * 1024;
    private static readonly Lazy<HttpClient> SharedClient = new(CreateClient);
    private static readonly string AppVersion = typeof(UpdateService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    private readonly HttpClient? _client;
    private readonly string? _downloads;
    private readonly bool? _windows;
    public string CurrentVersion { get; } = AppVersion;

    public UpdateService()
    {
        if (OperatingSystem.IsWindows()) _windows = true;
        else if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            _windows = false;
    }

    internal UpdateService(HttpClient client, string currentVersion, bool windows, string downloads)
    {
        _client = client;
        CurrentVersion = currentVersion;
        _windows = windows;
        _downloads = downloads;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 2 * 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("MintOtp", AppVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private string AssetName(Version version) => _windows switch
    {
        true => $"MintOtp-{version}-Windows-x64-Portable.exe",
        false => $"Mint-{version}-AppleSilicon.dmg",
        _ => throw new PlatformNotSupportedException()
    };

    internal void Validate(UpdateInfo update)
    {
        string expected = AssetName(update.Version);
        if (update.Version <= Version.Parse(CurrentVersion) ||
            (update.Tag != $"v{update.Version}" && update.Tag != update.Version.ToString()) ||
            update.AssetName != expected ||
            update.DownloadUrl != $"https://github.com/{Repository}/releases/download/{update.Tag}/{expected}" ||
            update.Size is <= 0 or > MaxDownloadBytes ||
            update.Sha256 is not { Length: 64 } || !update.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Unexpected release asset or digest.");
    }

    public async Task<UpdateInfo?> CheckAsync(CancellationToken cancellation = default)
    {
        if (_windows is null) throw new PlatformNotSupportedException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await (_client ?? SharedClient.Value).GetAsync(
            $"https://api.github.com/repos/{Repository}/releases/latest", timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var release = await JsonSerializer.DeserializeAsync<ReleaseDto>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, timeout.Token).ConfigureAwait(false)
            ?? throw new InvalidDataException("Empty release.");
        if (release.Draft || release.Prerelease) return null;
        if (release.TagName is not { Length: > 0 } tag ||
            !Version.TryParse(tag.StartsWith('v') ? tag[1..] : tag, out var version) ||
            version.Build < 0 || version.Revision >= 0)
            throw new InvalidDataException("Unexpected release tag.");
        if (version <= Version.Parse(CurrentVersion)) return null;

        string expected = AssetName(version);
        var asset = release.Assets?.FirstOrDefault(item => item?.Name == expected);
        if (asset?.Digest is not { } digest || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Missing release asset or digest.");
        var update = new UpdateInfo(tag, version, expected, asset.BrowserDownloadUrl, asset.Size, digest[7..]);
        Validate(update);
        return update;
    }

    public async Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress = null,
        CancellationToken cancellation = default)
    {
        Validate(update);
        string downloads = Path.GetDirectoryName(DownloadPath(update))!;
        if (!Path.IsPathFullyQualified(downloads)) throw new DirectoryNotFoundException();
        Directory.CreateDirectory(downloads);
        string target = Path.Combine(downloads, update.AssetName);
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".download";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        CancellationToken token = timeout.Token;
        using var response = await (_client ?? SharedClient.Value).GetAsync(update.DownloadUrl,
            HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != update.Size)
            throw new InvalidDataException("Download size mismatch.");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        try
        {
            // FileShare.None blocks renaming on Windows until the stream has closed.
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[128 * 1024];
                long total = 0;
                while (true)
                {
                    int read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                    if (total > update.Size) throw new InvalidDataException("Download exceeded the expected size.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    progress?.Report((double)total / update.Size);
                }
                await output.FlushAsync(token).ConfigureAwait(false);
                if (total != update.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),
                        Convert.FromHexString(update.Sha256)))
                    throw new CryptographicException("Update verification failed.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
            AppLog.Write("update.downloaded", new { update.Tag, update.AssetName, update.Size });
            return target;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { AppLog.Write("update.cleanup_failed", error: error); }
        }
    }

    internal string DownloadPath(UpdateInfo update) => Path.Combine(
        _downloads ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        update.AssetName);

    internal async Task<SignedPackage> DownloadSignedAsync(UpdateInfo update)
    {
        Validate(update);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        byte[] signature = await (_client ?? SharedClient.Value).GetByteArrayAsync(update.DownloadUrl + ".sig", timeout.Token);
        if (signature.Length != 64) throw new InvalidDataException("Invalid release signature length.");
        var package = new SignedPackage(update, Convert.ToBase64String(signature));
        package.VerifySignature();
        string file = await DownloadAsync(update).ConfigureAwait(false);
        package.Verify(file);
        string sidecar = file + ".sig";
        string pending = sidecar + "." + Guid.NewGuid().ToString("N");
        try
        {
            await using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write))
                await output.WriteAsync(signature).ConfigureAwait(false);
            File.Move(pending, sidecar, overwrite: true);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
        return package;
    }

    internal SignedPackage? CachedPackage(UpdateInfo update)
    {
        try
        {
            Validate(update);
            string file = DownloadPath(update);
            if (!File.Exists(file) || !File.Exists(file + ".sig") || new FileInfo(file + ".sig").Length != 64) return null;
            var package = new SignedPackage(update, Convert.ToBase64String(File.ReadAllBytes(file + ".sig")));
            package.Verify(file);
            return package;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException)
        { return null; }
    }

    private string ReminderFile => Path.Combine(_downloads ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MintOtp", "update-reminder");

    internal bool Defer(UpdateInfo update, TimeSpan delay)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ReminderFile)!);
            File.WriteAllText(ReminderFile, update.Tag + "|" + DateTimeOffset.UtcNow.Add(delay).ToUnixTimeSeconds());
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return false; }
    }

    internal TimeSpan? RemainingDelay(UpdateInfo update)
    {
        try
        {
            if (!File.Exists(ReminderFile) || new FileInfo(ReminderFile).Length > 128) return null;
            var fields = File.ReadAllText(ReminderFile).Split('|');
            if (fields.Length == 2 && fields[0] == update.Tag && long.TryParse(fields[1], out long until))
            {
                long seconds = until - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (seconds is > 0 and <= 86400) return TimeSpan.FromSeconds(seconds);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        return null;
    }

    private sealed class ReleaseDto
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; set; }
        public bool Draft { get; set; }
        public bool Prerelease { get; set; }
        public ReleaseAssetDto?[]? Assets { get; set; }
    }

    private sealed class ReleaseAssetDto
    {
        public string? Name { get; set; }
        [JsonPropertyName("browser_download_url")]
        public string BrowserDownloadUrl { get; set; } = "";
        public long Size { get; set; }
        public string? Digest { get; set; }
    }
}
