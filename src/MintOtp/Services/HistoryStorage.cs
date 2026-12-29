using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using MintOtp.Core;

namespace MintOtp.Services;

internal static class HistoryStorage
{
    internal static HistoryVault ForCurrentUser()
    {
        string directory = Path.Combine(
            OperatingSystem.IsMacOS()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support")
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MintOtp", "Vault");
        return new HistoryVault(directory, PlatformUnlockStore.Create(directory));
    }

    internal static bool IsStorageError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException;

    internal static bool Capture(HistoryVault? vault, RecentAccounts recent, IReadOnlyList<ParsedAccount> accounts, bool automatic)
    {
        var batch = RecentAccounts.Snapshot(accounts, automatic ? "自动识别" : "手动解析");
        if (vault is null || !vault.IsConfigured)
        {
            recent.Add(batch);
            return true;
        }
        try
        {
            int saved = vault.Capture(batch);
            if (saved > 0) AppLog.Write("history.captured", new { records = saved });
            return true;
        }
        catch (Exception error) when (IsStorageError(error))
        {
            AppLog.Write("history.capture_failed", error: error);
            return false;
        }
    }
}
