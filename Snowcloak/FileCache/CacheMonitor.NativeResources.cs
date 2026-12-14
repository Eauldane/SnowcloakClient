using Snowcloak.API.Data.Enum;
using Snowcloak.Services.Mediator;

namespace Snowcloak.FileCache;

public sealed partial class CacheMonitor
{
    private readonly Lock _nativeWatchLock = new();
    private readonly Dictionary<ObjectKind, HashSet<string>> _nativeSources = [];
    private readonly Dictionary<string, CacheFolderWatcher> _nativeWatchers = new(StringComparer.OrdinalIgnoreCase);

    private void UpdateNativeResourceWatchers(NativeResourceSourcesMessage message)
    {
        lock (_nativeWatchLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_ipcManager.Domains.UsesNativeResources) return;
            _nativeSources[message.Kind] = message.Paths.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var directories = _nativeSources.Values.SelectMany(paths => paths).Select(Path.GetDirectoryName)
                .Where(path => path != null && Directory.Exists(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var directory in _nativeWatchers.Keys.Where(path => !directories.Contains(path)).ToArray())
            {
                _nativeWatchers[directory].Dispose();
                _nativeWatchers.Remove(directory);
            }
            foreach (var directory in directories)
            {
                if (_nativeWatchers.ContainsKey(directory!)) continue;
                _nativeWatchers.Add(directory!, new CacheFolderWatcher(directory!, false, true, TimeSpan.FromSeconds(1),
                    _pauseGate, HandleNativeResourceChanges, _backgroundTasks, Logger, "NativeResourceWatcher", 64 * 1024, false));
            }
        }
    }

    private void HandleNativeResourceChanges(Dictionary<string, WatcherChange> changes)
    {
        ObjectKind[] affected;
        lock (_nativeWatchLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_ipcManager.Domains.UsesNativeResources) return;
            var paths = changes.Keys.Concat(changes.Values.Select(change => change.OldPath).OfType<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths) _fileDbManager.NativeResources.Invalidate(path);
            affected = _nativeSources.Where(source => source.Value.Overlaps(paths)).Select(source => source.Key).ToArray();
        }
        foreach (var kind in affected) Mediator.Publish(new NativeResourceFilesChangedMessage(kind));
    }

    private void ClearNativeResourceWatchers()
    {
        lock (_nativeWatchLock)
        {
            foreach (var watcher in _nativeWatchers.Values) watcher.Dispose();
            _nativeWatchers.Clear();
            _nativeSources.Clear();
            _fileDbManager.NativeResources.Clear();
        }
    }
}
