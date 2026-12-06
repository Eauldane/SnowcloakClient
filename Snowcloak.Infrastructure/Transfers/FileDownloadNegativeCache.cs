using System.Collections.Concurrent;

namespace Snowcloak.Infrastructure.Transfers;

public enum FileDownloadNegativeReason
{
    Missing,
    Rejected,
    RateLimited,
    TemporarilyUnavailable,
    PrefetchBudgetExceeded,
    Forbidden,
}

public sealed record FileDownloadNegativeEntry(string Hash, FileDownloadNegativeReason Reason,
    DateTimeOffset ExpiresAt, string Message, int? QueuePosition);

public sealed class FileDownloadNegativeCache
{
    private readonly ConcurrentDictionary<string, FileDownloadNegativeEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    private static string Key(string scope, string hash) => scope + "|" + hash.ToUpperInvariant();

    public bool TryGet(string scope, string hash, out FileDownloadNegativeEntry entry)
    {
        var normalised = Key(scope, hash);
        if (_entries.TryGetValue(normalised, out entry!))
        {
            if (entry.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return true;
            }

            ((ICollection<KeyValuePair<string, FileDownloadNegativeEntry>>)_entries).Remove(new(normalised, entry));
        }

        entry = null!;
        return false;
    }

    public FileDownloadNegativeEntry Record(string scope, string hash, FileDownloadNegativeReason reason, TimeSpan lifetime,
        string message, int? queuePosition = null)
    {
        var normalised = Key(scope, hash);
        var boundedLifetime = lifetime <= TimeSpan.Zero ? TimeSpan.FromSeconds(5) : lifetime;
        var entry = new FileDownloadNegativeEntry(hash.ToUpperInvariant(), reason, DateTimeOffset.UtcNow.Add(boundedLifetime),
            message, queuePosition);
        return _entries.AddOrUpdate(normalised, entry, (_, current) => current.ExpiresAt >= entry.ExpiresAt ? current : entry);
    }

    public void Clear(string scope, string hash) => _entries.TryRemove(Key(scope, hash), out _);

    public void ClearMissing(string scope, string hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        var normalised = Key(scope, hash);
        if (_entries.TryGetValue(normalised, out var entry)
            && entry.Reason == FileDownloadNegativeReason.Missing)
        {
            ((ICollection<KeyValuePair<string, FileDownloadNegativeEntry>>)_entries).Remove(new(normalised, entry));
        }
    }
}
