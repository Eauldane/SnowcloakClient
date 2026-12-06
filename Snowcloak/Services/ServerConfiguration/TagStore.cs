using Snowcloak.Configuration;
using Snowcloak.Configuration.Models;
using System.Runtime.CompilerServices;

namespace Snowcloak.Services.ServerConfiguration;

public sealed class TagStore
{
    private readonly ServerRegistry _serverRegistry;
    private readonly ServerTagConfigService _serverTagConfig;
    private readonly ConditionalWeakTable<ServerTagStorage, object> _normalizedStorage = new();

    public TagStore(ServerRegistry serverRegistry, ServerTagConfigService serverTagConfig)
    {
        _serverRegistry = serverRegistry;
        _serverTagConfig = serverTagConfig;
    }

    public void AddOpenPairTag(string tag)
    {
        CurrentServerTagStorage().OpenPairTags.Add(tag);
        Save();
    }

    public void AddTag(string tag)
    {
        CurrentServerTagStorage().ServerAvailablePairTags.Add(tag);
        Save();
    }

    public void AddTagForUid(string uid, string tagName)
    {
        if (CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            if (tags.Contains(tagName, StringComparer.Ordinal)) return;
            tags.Add(tagName);
        }
        else
        {
            CurrentServerTagStorage().UidServerPairedUserTags[uid] = [tagName];
        }

        Save();
    }

    public bool ContainsOpenPairTag(string tag)
    {
        return CurrentServerTagStorage().OpenPairTags.Contains(tag);
    }

    public bool ContainsTag(string uid, string tag)
    {
        return CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags) && tags.Contains(tag, StringComparer.Ordinal);
    }

    public HashSet<string> GetServerAvailablePairTags()
    {
        return CurrentServerTagStorage().ServerAvailablePairTags;
    }

    public Dictionary<string, List<string>> GetUidServerPairedUserTags()
    {
        return CurrentServerTagStorage().UidServerPairedUserTags;
    }

    public HashSet<string> GetUidsForTag(string tag)
    {
        return CurrentServerTagStorage()
            .UidServerPairedUserTags
            .Where(p => p.Value.Contains(tag, StringComparer.Ordinal))
            .Select(p => p.Key)
            .ToHashSet(StringComparer.Ordinal);
    }

    public bool HasTags(string uid)
    {
        return CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags) && tags.Any();
    }

    public void RemoveOpenPairTag(string tag)
    {
        CurrentServerTagStorage().OpenPairTags.Remove(tag);
        Save();
    }

    public void RemoveTag(string tag)
    {
        CurrentServerTagStorage().ServerAvailablePairTags.Remove(tag);
        CurrentServerTagStorage().OpenPairTags.Remove(tag);
        foreach (var uid in GetUidsForTag(tag))
        {
            RemoveTagForUid(uid, tag, save: false);
        }

        Save();
    }

    public void RemoveTagForUid(string uid, string tagName, bool save = true)
    {
        if (CurrentServerTagStorage().UidServerPairedUserTags.TryGetValue(uid, out var tags))
        {
            if (tags.RemoveAll(tag => string.Equals(tag, tagName, StringComparison.Ordinal)) == 0) return;
            if (tags.Count == 0) CurrentServerTagStorage().UidServerPairedUserTags.Remove(uid);

            if (save)
            {
                Save();
            }
        }
    }

    public void RenameTag(string oldName, string newName)
    {
        if (string.Equals(oldName, newName, StringComparison.Ordinal)) return;
        var storage = CurrentServerTagStorage();
        storage.ServerAvailablePairTags.Remove(oldName);
        storage.ServerAvailablePairTags.Add(newName);
        if (storage.OpenPairTags.Remove(oldName)) storage.OpenPairTags.Add(newName);
        foreach (var tags in storage.UidServerPairedUserTags.Values)
        {
            if (tags.RemoveAll(tag => string.Equals(tag, oldName, StringComparison.Ordinal)) > 0
                && !tags.Contains(newName, StringComparer.Ordinal)) tags.Add(newName);
        }
        Save();
    }

    private void Save()
    {
        _serverTagConfig.Update(_ => { });
    }

    private ServerTagStorage CurrentServerTagStorage()
    {
        if (!_serverTagConfig.Current.ServerTagStorage.ContainsKey(_serverRegistry.CurrentApiUrl))
        {
            _serverTagConfig.Current.ServerTagStorage[_serverRegistry.CurrentApiUrl] = new ServerTagStorage();
        }

        var storage = _serverTagConfig.Current.ServerTagStorage[_serverRegistry.CurrentApiUrl];
        if (!_normalizedStorage.TryGetValue(storage, out _)) _normalizedStorage.GetValue(storage, NormalizeStorage);
        return storage;
    }

    private object NormalizeStorage(ServerTagStorage storage)
    {
        var changed = false;
        foreach (var entry in storage.UidServerPairedUserTags.ToArray())
        {
            var tags = entry.Value.Where(storage.ServerAvailablePairTags.Contains).Distinct(StringComparer.Ordinal).ToList();
            if (entry.Value.SequenceEqual(tags, StringComparer.Ordinal)) continue;
            foreach (var removed in entry.Value.Where(tag => !storage.ServerAvailablePairTags.Contains(tag)))
                storage.OpenPairTags.Remove(removed);
            if (tags.Count == 0) storage.UidServerPairedUserTags.Remove(entry.Key);
            else storage.UidServerPairedUserTags[entry.Key] = tags;
            changed = true;
        }
        if (changed) Save();
        return new object();
    }

}
