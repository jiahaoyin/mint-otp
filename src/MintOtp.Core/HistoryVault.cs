using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MintOtp.Core;

public sealed record HistoryRecord(DateTimeOffset Time, string Account, ParsedField[] Fields, string Original, string Source,
    string? GeneratedPassword = null)
{
    public string Title => string.IsNullOrEmpty(Account) ? "独立 2FA" : Account;
    public string Subtitle => $"{Time.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {Source}";

    public ParsedAccount? Restore()
    {
        var accounts = ClipboardParser.Parse(Original).Accounts;
        return accounts.Count == 1 ? accounts[0] with { Fields = Fields, GeneratedPassword = GeneratedPassword } : null;
    }

    public bool Matches(string query) => string.IsNullOrWhiteSpace(query) ||
        Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        GeneratedPassword?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
        Original.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Fields.Any(field => field.Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            field.Value.Contains(query, StringComparison.OrdinalIgnoreCase));
}

public sealed record HistoryLoad(HistoryRecord[] Records, int UnreadableCount);

/// <summary>Protects a temporary unlock ticket in the current OS user account.</summary>
public interface IUnlockTicketStore
{
    byte[]? Load();
    void Save(byte[] ticket);
    void Clear();
}

public sealed class HistoryVault(string directory, IUnlockTicketStore? ticketStore = null, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _access = new();
    private byte[]? _ticket;
    private bool _checkedStore;
    private long _issuedAt;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private const int Iterations = 600_000;
    private const int MaxRecordSize = 16 * 1024 * 1024;
    private const int Schema = 1;
    private string HeaderPath => Path.Combine(directory, "vault.json");
    private string ModePath => Path.Combine(directory, "capture");
    private string EntriesPath => Path.Combine(directory, "entries");
    // Only opaque, random entry names reach disk. Never put an account or a password hash in a file name.
    private readonly List<(string Identity, string Id, DateTimeOffset Time)> _recentIds = [];

    public bool IsConfigured => File.Exists(HeaderPath);
    public bool IsRecording => IsConfigured && (!File.Exists(ModePath) || File.ReadAllText(ModePath) == "on");
    public static bool IsValidPassword(string password) => password.Length is >= 6 and <= 256 && !string.IsNullOrWhiteSpace(password);
    public bool HasRecovery => IsConfigured && ReadHeader().Recovery is not null;
    public static string CreateRecoveryCode() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static string? RecoverySecret(string? email, string? code)
    {
        if (email is null && code is null) return null;
        string address = email?.Trim().ToLowerInvariant() ?? "";
        if (address.Length > 254 || !address.Contains('@') || !System.Net.Mail.MailAddress.TryCreate(address, out var parsed) ||
            parsed.Address != address || code?.Trim() is not { Length: 32 } value || !value.All(Uri.IsHexDigit))
            throw new ArgumentException("Invalid recovery details.");
        return "MintOtp/recovery/v1/" + address + "/" + value.ToUpperInvariant();
    }

    public void ResetPassword(string email, string code, string newPassword)
    {
        if (!IsValidPassword(newPassword)) throw new ArgumentException("Invalid history password.");
        var header = ReadHeader();
        var recovery = header.Recovery ?? throw new CryptographicException("Recovery is not configured.");
        string secret = RecoverySecret(email, code) ?? throw new CryptographicException();
        using var key = Unwrap(header, secret, recovery.Salt, recovery.PrivateKey);
        WriteHeader(key, newPassword, true, secret);
    }

    public void Setup(string password, string? email = null, string? recoveryCode = null)
    {
        if (!IsValidPassword(password)) throw new ArgumentException("Invalid history password length.");
        if (IsConfigured) throw new IOException("History is already configured.");
        using var key = RSA.Create(3072);
        WriteHeader(key, password, false, RecoverySecret(email, recoveryCode));
    }

    public void SetRecording(bool enabled) => AtomicWrite(ModePath, enabled ? "on"u8.ToArray() : "off"u8.ToArray(), true);

    public void ChangePassword(string oldPassword, string newPassword, string? email = null, string? recoveryCode = null)
    {
        if (!IsValidPassword(newPassword)) throw new ArgumentException("Invalid history password length.");
        using var key = ReadPrivateKey(oldPassword);
        WriteHeader(key, newPassword, true, RecoverySecret(email, recoveryCode), ReadHeader().Recovery);
    }

    public int Capture(IReadOnlyList<ParsedAccount> accounts, string source) =>
        Capture(RecentAccounts.Snapshot(accounts, source));

    public int Capture(IReadOnlyList<HistoryRecord> records)
    {
        lock (_recentIds) return SaveRecords(records);
    }

    private int SaveRecords(IReadOnlyList<HistoryRecord> records)
    {
        if (records.Count == 0 || !IsRecording) return 0;
        using var publicKey = RSA.Create();
        publicKey.ImportSubjectPublicKeyInfo(ReadHeader().PublicKey, out _);
        int saved = 0;
        // Oldest first keeps the newest rows in the bounded, in-memory identity map.
        foreach (var record in records.Reverse())
        {
            string identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(record.Original.Trim())));
            int index = _recentIds.FindIndex(row => row.Identity == identity);
            // A fresh copy may have arrived while the initial password was being set.
            if (index >= 0 && _recentIds[index].Time > record.Time) { saved++; continue; }
            string id = index < 0 ? Guid.NewGuid().ToString("N") : _recentIds[index].Id;
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(record);
            byte[] key = RandomNumberGenerator.GetBytes(32);
            try
            {
                byte[] wrappedKey = publicKey.Encrypt(key, RSAEncryptionPadding.OaepSHA256);
                var cipher = Encrypt(plain, key, EntryContext(id));
                byte[] encoded = JsonSerializer.SerializeToUtf8Bytes(new Entry(Schema, wrappedKey, cipher));
                if (encoded.Length > MaxRecordSize) throw new InvalidDataException("History record is too large.");
                AtomicWrite(Path.Combine(EntriesPath, id + ".entry"), encoded, index >= 0);
                if (index >= 0) _recentIds.RemoveAt(index);
                _recentIds.Insert(0, (identity, id, record.Time));
                if (_recentIds.Count > RecentAccounts.Limit) _recentIds.RemoveAt(RecentAccounts.Limit);
                saved++;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
                CryptographicOperations.ZeroMemory(key);
            }
        }
        return saved;
    }

    public HistorySession Unlock(string password) => new(ReadPrivateKey(password), EntriesPath);

    // The app owns a fixed-duration lease. Each view uses a separate disposable RSA session.
    // A lease holds the wrapping key, never the user's text password or decoded accounts.
    public HistorySession UnlockForDay(string password)
    {
        if (!IsValidPassword(password)) throw new CryptographicException("Invalid vault password.");
        var header = ReadHeader();
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(password, header.Salt, Iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            var session = new HistorySession(OpenKey(header, header.PrivateKey, key), EntriesPath);
            lock (_access)
            {
                ForgetUnlock();
                _issuedAt = _time.GetTimestamp();
                _ticket = new byte[72];
                BitConverter.TryWriteBytes(_ticket.AsSpan(), _time.GetUtcNow().UtcTicks);
                header.Salt.CopyTo(_ticket, 8);
                key.CopyTo(_ticket, 40);
                try { ticketStore?.Save(_ticket); }
                catch (Exception error) when (TicketError(error)) { /* Continue with memory-only access. */ }
            }
            return session;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public bool IsUnlocked
    {
        get
        {
            lock (_access)
            {
                if (_ticket is not { Length: 72 } ticket) return false;
                var now = _time.GetUtcNow().UtcTicks;
                long start = BitConverter.ToInt64(ticket);
                if (start > 0 && start <= now && now - start < Lifetime.Ticks &&
                    _time.GetElapsedTime(_issuedAt) < Lifetime) return true;
                ForgetUnlock();
                return false;
            }
        }
    }

    public HistorySession? Resume()
    {
        lock (_access)
        {
            try
            {
                if (!_checkedStore)
                {
                    _checkedStore = true;
                    _issuedAt = _time.GetTimestamp();
                    _ticket = ticketStore?.Load();
                }
                if (_ticket is null) return null;
                if (_ticket.Length != 72) { ForgetUnlock(); return null; }
                if (!IsUnlocked) return null;
                var header = ReadHeader();
                if (header.Salt.AsSpan().SequenceEqual(_ticket.AsSpan(8, 32)))
                    return new HistorySession(OpenKey(header, header.PrivateKey, _ticket.AsSpan(40)), EntriesPath);
            }
            catch (Exception error) when (TicketError(error) || error is InvalidDataException or JsonException) { }
            ForgetUnlock();
            return null;
        }
    }

    public void ForgetUnlock()
    {
        lock (_access)
        {
            _checkedStore = true;
            if (_ticket is not null) CryptographicOperations.ZeroMemory(_ticket);
            _ticket = null;
            if (!IsConfigured) return;
            try { ticketStore?.Clear(); }
            catch (Exception error) when (TicketError(error)) { }
        }
    }

    private static bool TicketError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        CryptographicException or PlatformNotSupportedException or ArgumentException or System.ComponentModel.Win32Exception;

    private Header ReadHeader()
    {
        if (new FileInfo(HeaderPath).Length > 32 * 1024) throw new InvalidDataException("Invalid vault header.");
        var header = JsonSerializer.Deserialize<Header>(File.ReadAllBytes(HeaderPath));
        if (header is not { Version: Schema, Salt.Length: 32, PublicKey.Length: > 0, PrivateKey: not null })
            throw new InvalidDataException("Unsupported vault header.");
        return header;
    }

    private RSA ReadPrivateKey(string password)
    {
        if (!IsValidPassword(password)) throw new CryptographicException("Invalid vault password.");
        var header = ReadHeader();
        return Unwrap(header, password, header.Salt, header.PrivateKey);
    }

    private static RSA Unwrap(Header header, string password, byte[] salt, Cipher cipher)
    {
        if (salt is not { Length: 32 } || cipher is null) throw new InvalidDataException();
        byte[] wrappingKey = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        try { return OpenKey(header, cipher, wrappingKey); }
        finally { CryptographicOperations.ZeroMemory(wrappingKey); }
    }

    private static RSA OpenKey(Header header, Cipher cipher, ReadOnlySpan<byte> wrappingKey)
    {
        byte[] privateKey = Decrypt(cipher, wrappingKey, header.PublicKey);
        try
        {
            var rsa = RSA.Create();
            try
            {
                rsa.ImportPkcs8PrivateKey(privateKey, out _);
                if (!rsa.ExportSubjectPublicKeyInfo().SequenceEqual(header.PublicKey))
                    throw new CryptographicException("Vault keys do not match.");
                return rsa;
            }
            catch { rsa.Dispose(); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(privateKey); }
    }

    private void WriteHeader(RSA key, string password, bool overwrite, string? secret, Recovery? recovery = null)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(32);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        byte[] wrappingKey = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        byte[] privateKey = key.ExportPkcs8PrivateKey();
        try
        {
            if (secret is not null)
            {
                byte[] recoverySalt = RandomNumberGenerator.GetBytes(32);
                byte[] recoveryKey = Rfc2898DeriveBytes.Pbkdf2(secret, recoverySalt, Iterations, HashAlgorithmName.SHA256, 32);
                try { recovery = new Recovery(recoverySalt, Encrypt(privateKey, recoveryKey, publicKey)); }
                finally { CryptographicOperations.ZeroMemory(recoveryKey); }
            }
            var header = new Header(Schema, salt, publicKey, Encrypt(privateKey, wrappingKey, publicKey), recovery);
            AtomicWrite(HeaderPath, JsonSerializer.SerializeToUtf8Bytes(header), overwrite);
            if (overwrite) ForgetUnlock();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrappingKey);
            CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    private static Cipher Encrypt(byte[] plaintext, byte[] key, byte[] context)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] tag = new byte[16];
        byte[] ciphertext = new byte[plaintext.Length];
        using var aes = new AesGcm(key, tag.Length);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, context);
        return new Cipher(nonce, tag, ciphertext);
    }

    private static byte[] Decrypt(Cipher cipher, ReadOnlySpan<byte> key, byte[] context)
    {
        if (cipher is not { Nonce.Length: 12, Tag.Length: 16, Data: not null })
            throw new InvalidDataException("Invalid encrypted data.");
        byte[] plaintext = new byte[cipher.Data.Length];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(cipher.Nonce, cipher.Data, cipher.Tag, plaintext, context);
        return plaintext;
    }

    private static byte[] EntryContext(string id) => Encoding.ASCII.GetBytes("MintOtp/history/v1/" + id);

    private static void AtomicWrite(string path, byte[] contents, bool overwrite)
    {
        string parent = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(parent);
        else Directory.CreateDirectory(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string tempPath = Path.Combine(parent, Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var output = new FileStream(tempPath, options))
            {
                output.Write(contents);
                output.Flush(flushToDisk: true);
            }
            File.Move(tempPath, path, overwrite);
        }
        finally { if (File.Exists(tempPath)) File.Delete(tempPath); }
    }

    private sealed record Cipher(byte[] Nonce, byte[] Tag, byte[] Data);
    private sealed record Recovery(byte[] Salt, Cipher PrivateKey);
    private sealed record Header(int Version, byte[] Salt, byte[] PublicKey, Cipher PrivateKey, Recovery? Recovery = null);
    private sealed record Entry(int Version, byte[] WrappedKey, Cipher Cipher);

    public sealed class HistorySession : IDisposable
    {
        private readonly RSA _key;
        private readonly string _entriesPath;
        private readonly Dictionary<string, (DateTime Modified, HistoryRecord Record)> _decoded = new(StringComparer.Ordinal);

        internal HistorySession(RSA key, string entriesPath)
        {
            _key = key;
            _entriesPath = entriesPath;
        }

        public HistoryLoad Read(CancellationToken cancellation = default)
        {
            if (!Directory.Exists(_entriesPath)) return new([], 0);
            int unreadable = 0;
            var records = new List<HistoryRecord>();
            foreach (var path in Directory.EnumerateFiles(_entriesPath, "*.entry"))
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    var file = new FileInfo(path);
                    if (!_decoded.TryGetValue(path, out var cached) || cached.Modified != file.LastWriteTimeUtc)
                    {
                        if (file.Length > MaxRecordSize) throw new InvalidDataException();
                        HistoryRecord record;
                        string id = Path.GetFileNameWithoutExtension(path);
                        var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(path));
                        if (entry is not { Version: Schema, WrappedKey.Length: > 0, Cipher: not null }) throw new InvalidDataException();
                        byte[] key = _key.Decrypt(entry.WrappedKey, RSAEncryptionPadding.OaepSHA256);
                        try
                        {
                            byte[] plain = Decrypt(entry.Cipher, key, EntryContext(id));
                            try { record = JsonSerializer.Deserialize<HistoryRecord>(plain) ?? throw new InvalidDataException(); }
                            finally { CryptographicOperations.ZeroMemory(plain); }
                        }
                        finally { CryptographicOperations.ZeroMemory(key); }
                        cached = (file.LastWriteTimeUtc, record);
                        _decoded[path] = cached;
                    }
                    records.Add(cached.Record);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or CryptographicException)
                { unreadable++; }
            }
            return new(records.OrderByDescending(entry => entry.Time).ToArray(), unreadable);
        }

        public void Dispose()
        {
            _decoded.Clear();
            _key.Dispose();
        }
    }
}
