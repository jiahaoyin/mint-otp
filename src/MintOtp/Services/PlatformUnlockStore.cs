using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using MintOtp.Core;

namespace MintOtp.Services;

internal static class PlatformUnlockStore
{
    public static IUnlockTicketStore? Create(string folder)
    {
        if (OperatingSystem.IsMacOS())
        {
            // Each vault has a separate keychain entry, including isolated test profiles.
            byte[] path = System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(folder));
            return new LoginKeychain("vault-" + Convert.ToHexString(SHA256.HashData(path)));
        }
#if WINDOWS
        if (OperatingSystem.IsWindows()) return new WindowsTicket(Path.Combine(folder, "unlock.dpapi"));
#endif
        return null;
    }

#if WINDOWS
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private sealed class WindowsTicket(string path) : IUnlockTicketStore
    {
        public byte[]? Load()
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 4096) return null;
            return ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        }

        public void Save(byte[] ticket)
        {
            byte[] data = ProtectedData.Protect(ticket, null, DataProtectionScope.CurrentUser);
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(temp, data);
                File.Move(temp, path, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        public void Clear() => File.Delete(path);
    }
#endif

    // Pass the ticket to Security.framework in memory, never via a command line.
    private sealed class LoginKeychain(string account) : IUnlockTicketStore
    {
        private const string Security = "/System/Library/Frameworks/Security.framework/Security";
        private const string Service = "app.mintotp.desktop.unlock";
        private const int NotFound = -25300;

        public byte[]? Load()
        {
            int status = SecKeychainFindGenericPassword(0, Service.Length, Service, account.Length, account,
                out int length, out nint data, out nint item);
            if (status != 0) return null;
            try
            {
                if (length != 72) throw new InvalidDataException();
                byte[] bytes = new byte[length];
                Marshal.Copy(data, bytes, 0, length);
                return bytes;
            }
            finally { SecKeychainItemFreeContent(0, data); CFRelease(item); }
        }

        public void Save(byte[] ticket)
        {
            int status = SecKeychainAddGenericPassword(0, Service.Length, Service, account.Length, account,
                ticket.Length, ticket, 0);
            if (status != 0) throw new CryptographicException("Keychain unavailable.");
        }

        public void Clear()
        {
            int status = SecKeychainFindGenericPassword(0, Service.Length, Service, account.Length, account,
                0, 0, out nint item);
            if (status == NotFound) return;
            if (status != 0) throw new CryptographicException("Keychain unavailable.");
            try { if (SecKeychainItemDelete(item) != 0) throw new CryptographicException("Cannot lock keychain item."); }
            finally { CFRelease(item); }
        }

        [DllImport(Security)] private static extern int SecKeychainFindGenericPassword(nint keychain, int serviceLength,
            string service, int accountLength, string account, nint length, nint data, out nint item);
        [DllImport(Security)] private static extern int SecKeychainFindGenericPassword(nint keychain, int serviceLength,
            string service, int accountLength, string account, out int length, out nint data, out nint item);
        [DllImport(Security)] private static extern int SecKeychainAddGenericPassword(nint keychain, int serviceLength,
            string service, int accountLength, string account, int length, byte[] bytes, nint item);
        [DllImport(Security)] private static extern int SecKeychainItemFreeContent(nint attributes, nint data);
        [DllImport(Security)] private static extern int SecKeychainItemDelete(nint item);
        [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
        private static extern void CFRelease(nint item);
    }
}
