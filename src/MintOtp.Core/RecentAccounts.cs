namespace MintOtp.Core;

/// <summary>Session-only until the user enables the vault. The most recent batch keeps its input order.</summary>
public sealed class RecentAccounts
{
    public const int Limit = 100;
    public HistoryRecord[] Items { get; private set; } = [];

    public static HistoryRecord[] Snapshot(IEnumerable<ParsedAccount> accounts, string source)
    {
        var now = DateTimeOffset.Now;
        return accounts.Where(a => a.Otp is not null || a.HasEmailAndPassword)
            .DistinctBy(a => a.SourceText.Trim(), StringComparer.Ordinal)
            .Select((a, index) => new HistoryRecord(now.AddTicks(-index), a.Account, a.Fields.ToArray(),
                a.SourceText, source, a.GeneratedPassword ?? RandomPasswordGenerator.Generate()))
            .ToArray();
    }

    public static HistoryRecord[] Latest(IEnumerable<HistoryRecord> newestFirst) =>
        newestFirst.DistinctBy(record => record.Original.Trim(), StringComparer.Ordinal).Take(Limit).ToArray();

    public void Add(HistoryRecord[] batch) => Items = Latest(batch.Concat(Items));

    public void Clear() => Items = [];
}
