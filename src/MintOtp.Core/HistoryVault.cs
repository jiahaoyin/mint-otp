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

/// <summary>Only the public key is needed to save records while the history window is locked.</summary>
public sealed class HistoryVault(string directory)
{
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
    public static bool IsValidPassword(string password) => password.Length is >= 12 and <= 256;

    public void Setup(string password)
    {
        if (!IsValidPassword(password)) throw new ArgumentException("Invalid history password length.");
        if (IsConfigured) throw new IOException("History is already configured.");
        using var key = RSA.Create(3072);
        WriteHeader(key, password, overwrite: false);
    }

    public void SetRecording(bool enabled) => AtomicWrite(ModePath, enabled ? "on"u8.ToArray() : "off"u8.ToArray(), true);

    public void ChangePassword(string oldPassword, string newPassword)
    {
        if (!IsValidPassword(newPassword)) throw new ArgumentException("Invalid history password length.");
        using var key = ReadPrivateKey(oldPassword);
        WriteHeader(key, newPassword, overwrite: true);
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
        byte[] wrappingKey = Rfc2898DeriveBytes.Pbkdf2(password, header.Salt, Iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            byte[] privateKey = Decrypt(header.PrivateKey, wrappingKey, header.PublicKey);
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
        finally { CryptographicOperations.ZeroMemory(wrappingKey); }
    }

    private void WriteHeader(RSA key, string password, bool overwrite)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(32);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        byte[] wrappingKey = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        byte[] privateKey = key.ExportPkcs8PrivateKey();
        try
        {
            var header = new Header(Schema, salt, publicKey, Encrypt(privateKey, wrappingKey, publicKey));
            AtomicWrite(HeaderPath, JsonSerializer.SerializeToUtf8Bytes(header), overwrite);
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

    private static byte[] Decrypt(Cipher cipher, byte[] key, byte[] context)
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
    private sealed record Header(int Version, byte[] Salt, byte[] PublicKey, Cipher PrivateKey);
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
