using Snowcloak.Utils;
using System.Globalization;

namespace Snowcloak.FileCache;

internal sealed class NativeResourceIndex
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, FileCacheEntity> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<FileCacheEntity>> _byHash = new(StringComparer.OrdinalIgnoreCase);
    private long _revision;

    public long Revision => Volatile.Read(ref _revision);

    public async Task<FileCacheEntity> IndexAsync(string source, string extension, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file = new FileInfo(source);
        var length = file.Length;
        var ticks = file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        lock (_lock)
        {
            if (_byPath.TryGetValue(file.FullName, out var existing) && existing.Size == length
                && string.Equals(existing.LastModifiedDateTicks, ticks, StringComparison.Ordinal)
                && string.Equals(existing.NativeExtension, extension, StringComparison.OrdinalIgnoreCase))
                return existing;
        }

        var hash = await Crypto.GetFileHashAsync(file.FullName, token).ConfigureAwait(false);
        var entry = new FileCacheEntity(hash, file.FullName, ticks, length) { NativeExtension = extension };
        entry.SetResolvedFilePath(file.FullName);
        if (!IsCurrent(entry)) throw new IOException("The resource changed during capture.");

        lock (_lock)
        {
            Remove(file.FullName);
            _byPath.Add(file.FullName, entry);
            if (!_byHash.TryGetValue(hash, out var entries))
            {
                entries = [];
                _byHash.Add(hash, entries);
            }
            entries.Add(entry);
            _revision++;
        }
        return entry;
    }

    public List<FileCacheEntity> Find(string hash)
    {
        List<FileCacheEntity> matches;
        lock (_lock)
        {
            if (!_byHash.TryGetValue(hash, out var entries)) return [];
            matches = [.. entries];
        }
        matches.RemoveAll(entry => !IsCurrent(entry));
        return matches;
    }

    public void Invalidate(string path)
    {
        lock (_lock) Remove(Path.GetFullPath(path));
    }

    public void Clear()
    {
        lock (_lock)
        {
            _byPath.Clear();
            _byHash.Clear();
            _revision++;
        }
    }

    private void Remove(string path)
    {
        if (!_byPath.Remove(path, out var entry)) return;
        var entries = _byHash[entry.Hash];
        entries.Remove(entry);
        if (entries.Count == 0) _byHash.Remove(entry.Hash);
        _revision++;
    }

    private static bool IsCurrent(FileCacheEntity entry)
    {
        var file = new FileInfo(entry.ResolvedFilepath);
        return file.Exists && file.Length == entry.Size
            && string.Equals(file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), entry.LastModifiedDateTicks, StringComparison.Ordinal);
    }
}
