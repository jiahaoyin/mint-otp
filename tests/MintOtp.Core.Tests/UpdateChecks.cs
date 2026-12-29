using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MintOtp.Services;

internal static class UpdateChecks
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(send(request));
        }
    }

    public static void Run(Action<string, Action> test)
    {
        string downloads = Path.Combine(Environment.CurrentDirectory, "artifacts", "update-tests", Guid.NewGuid().ToString("N"));
        const string feed = "https://api.github.com/repos/jiahaoyin/mint-otp/releases/latest";
        const string win = "MintOtp-1.5.2-Windows-x64-Portable.exe";
        const string mac = "Mint-1.5.2-AppleSilicon.dmg";
        const string prefix = "https://github.com/jiahaoyin/mint-otp/releases/download/v1.5.2/";
        byte[] payload = "public fixture, not executable"u8.ToArray();
        string digest = "sha256:" + Convert.ToHexString(SHA256.HashData(payload));
        string Release(string name = win, string? url = null, string? hash = null, string tag = "v1.5.2",
            bool draft = false, bool prerelease = false, long? size = null) =>
            JsonSerializer.Serialize(new
            {
                tag_name = tag, draft, prerelease,
                assets = new[] { new { name, browser_download_url = url ?? prefix + name, size = size ?? payload.Length, digest = hash ?? digest } }
            });
        string json = Release();
        byte[] content = payload;
        int downloadsRequested = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            Require(request.Method == HttpMethod.Get && request.Content is null);
            if (request.RequestUri?.AbsoluteUri == feed)
                return new(HttpStatusCode.OK) { Content = new StringContent(json) };
            Require(request.RequestUri?.AbsoluteUri == prefix + win);
            downloadsRequested++;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        }));
        var service = new UpdateService(http, "1.5.1", true, downloads);
        UpdateInfo? Check(string data, bool windows = true)
        {
            json = data;
            return new UpdateService(http, "1.5.1", windows, downloads).CheckAsync().GetAwaiter().GetResult();
        }
        test("Automatic checks select the right OS package without downloading it", () =>
        {
            Require(Check(Release())?.AssetName == win);
            Require(Check(Release(mac), false)?.AssetName == mac);
            Require(downloadsRequested == 0 && !Directory.Exists(downloads));
        });
        test("Older, current, draft and preview versions are not offered", () =>
        {
            Require(Check(Release(tag: "v1.4.3")) is null && Check(Release(tag: "v1.5.1")) is null);
            Require(Check(Release(draft: true)) is null && Check(Release(prerelease: true)) is null);
        });
        test("Missing digest, invalid size, cross-repository URL and wrong platform fail closed", () =>
        {
            foreach (var data in new[] { Release(hash: ""), Release(hash: "sha256:" + new string('g', 64)),
                Release(size: 0), Release(size: 300_000_000), Release(mac),
                Release(url: prefix.Replace("jiahaoyin", "other") + win), Release(url: "http://example.com/" + win),
                """{"tag_name":"v1.5.2","assets":[null,{"digest":null}]}""" })
                Expect<InvalidDataException>(() => Check(data));
        });
        test("Offline startup and malformed responses restore the check action without enabling downloads", () =>
        {
            using var offline = new HttpClient(new Handler(_ => throw new HttpRequestException()));
            json = "{bad json";
            foreach (var client in new[] { offline, http })
            {
                bool canCheck = false, canDownload = true;
                var controller = new UpdateController(new UpdateService(client, "1.5.1", true, downloads),
                    (_, check, download) => { canCheck = check; canDownload = download; });
                controller.CheckAsync().GetAwaiter().GetResult();
                Require(canCheck && !canDownload && downloadsRequested == 0);
            }
        });
        test("A successful recheck enables downloads, a subsequent error disables stale actions", () =>
        {
            bool canDownload = false;
            var controller = new UpdateController(service, (_, _, download) => canDownload = download);
            json = Release();
            controller.CheckAsync().GetAwaiter().GetResult();
            Require(canDownload);
            json = "null";
            controller.CheckAsync(true).GetAwaiter().GetResult();
            controller.DownloadAsync().GetAwaiter().GetResult();
            Require(!canDownload && downloadsRequested == 0);
        });
        test("Download validates file names and origin again before any network or file access", () =>
        {
            var info = Check(Release())!;
            Expect<InvalidDataException>(() => service.DownloadAsync(info with { AssetName = "../test.exe" }).GetAwaiter().GetResult());
            Expect<InvalidDataException>(() => service.DownloadAsync(info with { DownloadUrl = prefix + mac }).GetAwaiter().GetResult());
            Require(downloadsRequested == 0);
        });
        test("Verified download is closed before rename and contains the expected bytes", () =>
        {
            content = payload;
            string path = service.DownloadAsync(Check(Release())!).GetAwaiter().GetResult();
            Require(path == Path.Combine(downloads, win) && File.ReadAllBytes(path).SequenceEqual(payload));
            Require(Directory.GetFiles(downloads).Length == 1);
        });
        test("Digest mismatch, short download and cancellation preserve the existing file", () =>
        {
            var info = Check(Release())!;
            string target = Path.Combine(downloads, win);
            Directory.CreateDirectory(downloads);
            File.WriteAllText(target, "preserve");
            content = new byte[payload.Length];
            Expect<CryptographicException>(() => service.DownloadAsync(info).GetAwaiter().GetResult());
            content = payload[..3];
            Expect<InvalidDataException>(() => service.DownloadAsync(info).GetAwaiter().GetResult());
            Expect<OperationCanceledException>(() => service.DownloadAsync(info, cancellation: new(true)).GetAwaiter().GetResult());
            Require(File.ReadAllText(target) == "preserve" && Directory.GetFiles(downloads).Length == 1);
        });
        test("Deferral persists for this tag, manual checking bypasses it and a newer release is independent", () =>
        {
            var info = Check(Release())!;
            Require(service.Defer(info, TimeSpan.FromHours(24)));
            var restarted = new UpdateService(http, "1.5.1", true, downloads);
            Require(restarted.RemainingDelay(info)?.TotalHours is > 23 and <= 24);
            Require(restarted.RemainingDelay(info with { Tag = "v1.5.3" }) is null);
            var updates = new UpdateController(restarted, (_, _, _) => { });
            updates.CheckAsync().GetAwaiter().GetResult();
            Require(!updates.CanDefer && !updates.CanInstall);
            updates.CheckAsync(true).GetAwaiter().GetResult();
            Require(updates.CanDefer && !updates.CanInstall);
            Require(service.Defer(info, TimeSpan.FromSeconds(-10)) && service.RemainingDelay(info) is null);
        });
        test("An untrusted release signature is rejected before the executable is fetched or replaced", () =>
        {
            var update = Check(Release())!;
            int requests = 0;
            using var fake = new HttpClient(new Handler(request =>
            {
                requests++;
                Require(request.RequestUri!.AbsoluteUri == update.DownloadUrl + ".sig");
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[64]) };
            }));
            var verifier = new UpdateService(fake, "1.5.1", true, downloads);
            Expect<CryptographicException>(() => verifier.DownloadSignedAsync(update).GetAwaiter().GetResult());
            Require(requests == 1 && File.ReadAllText(verifier.DownloadPath(update)) == "preserve");
            Require(verifier.CachedPackage(update) is null);
        });
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Update invariant failed.");
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
