using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Snowcloak.Utils;

namespace Snowcloak.FileCache;

internal sealed class InstalledResourceIndex(ILogger logger)
{
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private string[] _catalog = [];
    private readonly ConcurrentDictionary<string, InstalledResource> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private ILookup<string, InstalledResource> _byHash = Array.Empty<InstalledResource>()
        .ToLookup(file => file.Hash, StringComparer.OrdinalIgnoreCase);

    public async Task<Dictionary<string, InstalledResource>> FindAsync(string[] catalog, HashSet<string> hashes, CancellationToken token)
    {
        await _indexLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_catalog, catalog))
            {
                var activePaths = catalog.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var path in _byPath.Keys)
                {
                    if (!activePaths.Contains(path)) _byPath.TryRemove(path, out _);
                }
                _catalog = catalog;
                RebuildHashLookup();
            }

            var matches = FindMatches(hashes);
            if (matches.Count == hashes.Count) return matches;

            await Parallel.ForEachAsync(catalog, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 4 },
                IndexFileAsync).ConfigureAwait(false);
            RebuildHashLookup();
            return FindMatches(hashes);
        }
        finally
        {
            _indexLock.Release();
        }
    }

    private void RebuildHashLookup()
        => _byHash = _byPath.Values.ToLookup(file => file.Hash, StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, InstalledResource> FindMatches(HashSet<string> hashes)
    {
        var matches = new Dictionary<string, InstalledResource>(StringComparer.OrdinalIgnoreCase);
        foreach (var hash in hashes)
        {
            var match = _byHash[hash].FirstOrDefault(file => file.IsCurrent());
            if (match != null) matches.Add(hash, match);
        }
        return matches;
    }

    private async ValueTask IndexFileAsync(string path, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path)) return;
        try
        {
            var file = new FileInfo(path);
            if (_byPath.TryGetValue(path, out var previous) && previous.Matches(file)) return;
            _byPath.TryRemove(path, out _);
            if (!file.Exists) return;

            var updated = new InstalledResource(await Crypto.GetFileHashAsync(path, token).ConfigureAwait(false),
                path, file.Length, file.LastWriteTimeUtc);
            if (updated.IsCurrent()) _byPath[path] = updated;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not index installed resource {Path}", path);
        }
    }
}

internal sealed record InstalledResource(string Hash, string Path, long Size, DateTime LastWriteTimeUtc)
{
    public bool IsCurrent() => Matches(new FileInfo(Path));

    public bool Matches(FileInfo file)
        => file.Exists && file.LastWriteTimeUtc == LastWriteTimeUtc && file.Length == Size;
}
