using Snowcloak.API.Dto.CharaData;
using Snowcloak.Services.CharaData.Models;
using System.Collections.Concurrent;
using System.Threading;

namespace Snowcloak.Services.CharaData;

public sealed class MetaInfoCache
{
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly CharaDataNearbyManager _nearbyManager;
    private readonly CharaDataCharacterHandler _characterHandler;
    private readonly ConcurrentDictionary<string, CharaDataMetaInfoExtendedDto?> _cache = [];
    private readonly ConcurrentDictionary<string, DateTime> _downloadCooldowns = [];
    private readonly Lock _distributionLock = new();
    private long _generation;
    private readonly Dictionary<string, CharaDataMetaInfoExtendedDto> _shared = new(StringComparer.Ordinal);

    public MetaInfoCache(DalamudUtilService dalamudUtilService, CharaDataNearbyManager nearbyManager,
        CharaDataCharacterHandler characterHandler)
    {
        _dalamudUtilService = dalamudUtilService;
        _nearbyManager = nearbyManager;
        _characterHandler = characterHandler;
    }

    public bool TryGet(string key, out CharaDataMetaInfoExtendedDto? metaInfo)
    {
        lock (_distributionLock)
        {
            var found = _cache.TryGetValue(key, out metaInfo);
            if (_shared.TryGetValue(key, out var shared))
            {
                if (metaInfo == null || shared.UpdatedDate > metaInfo.UpdatedDate) metaInfo = shared;
                return true;
            }
            return found;
        }
    }

    public void ReplaceShared(IEnumerable<CharaDataMetaInfoExtendedDto> entries)
    {
        lock (_distributionLock)
        {
            _shared.Clear();
            foreach (var entry in entries)
            {
                _shared[entry.FullId] = entry;
                if (_cache.TryGetValue(entry.FullId, out var cached) && cached == null)
                    _cache.Remove(entry.FullId, out _);
            }
            Distribute();
        }
    }

    public void StoreDownloaded(CharaDataMetaInfoExtendedDto entry)
    {
        lock (_distributionLock)
        {
            _cache[entry.FullId] = entry;
            Distribute();
        }
    }

    public void StoreFailure(string key)
    {
        lock (_distributionLock)
        {
            _shared.Remove(key);
            _cache[key] = null;
        }
    }

    public void Remove(string fullId)
    {
        lock (_distributionLock)
        {
            _cache.Remove(fullId, out _);
            _shared.Remove(fullId);
        }
    }

    public void Clear()
    {
        lock (_distributionLock)
        {
            _generation++;
            _cache.Clear();
            _shared.Clear();
            _downloadCooldowns.Clear();
            Distribute();
        }
    }

    public async Task<CharaDataMetaInfoExtendedDto> CacheOwn(CharaDataFullExtendedDto ownCharaData, Func<bool>? isCurrent = null)
    {
        var metaInfo = new CharaDataMetaInfoDto(ownCharaData.Id, ownCharaData.Uploader)
        {
            Description = ownCharaData.Description,
            UpdatedDate = ownCharaData.UpdatedDate,
            CanBeDownloaded = !string.IsNullOrEmpty(ownCharaData.GlamourerData) && (ownCharaData.OriginalFiles.Count == ownCharaData.FileGamePaths.Count),
            PoseData = ownCharaData.PoseData,
        };

        return await CacheMeta(metaInfo, isOwnData: true, isCurrent: isCurrent).ConfigureAwait(false);
    }

    public async Task<CharaDataMetaInfoExtendedDto> CacheMeta(CharaDataMetaInfoDto metaInfo, bool isOwnData = false, Func<bool>? isCurrent = null)
    {
        var generation = Volatile.Read(ref _generation);
        var extended = await CharaDataMetaInfoExtendedDto.Create(metaInfo, _dalamudUtilService, isOwnData).ConfigureAwait(false);
        lock (_distributionLock)
        {
            if (generation != _generation || isCurrent?.Invoke() == false) return extended;
            _cache[extended.FullId] = extended;
            Distribute();
        }

        return extended;
    }

    public void Distribute()
    {
        lock (_distributionLock)
        {
            var snapshot = _cache.ToDictionary();
            foreach (var entry in _shared)
            {
                if (!snapshot.TryGetValue(entry.Key, out var cached) || cached == null || entry.Value.UpdatedDate > cached.UpdatedDate)
                    snapshot[entry.Key] = entry.Value;
            }
            _nearbyManager.UpdateSharedData(snapshot);
            _characterHandler.UpdateHandledData(snapshot);
        }
    }

    public void MarkDownloaded(string code) => _downloadCooldowns[code] = DateTime.UtcNow.AddSeconds(10);

    public bool IsInTimeout(string key) => _downloadCooldowns.TryGetValue(key, out var expiry) && expiry > DateTime.UtcNow;
}
