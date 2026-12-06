using ElezenTools.Services;
using System.Collections.Concurrent;
using Snowcloak.API.Data;
using Snowcloak.API.Dto.CharaData;
using ElezenTools.Core.Async;
using Microsoft.Extensions.Logging;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services.CharaData.Models;
using Snowcloak.WebAPI;

namespace Snowcloak.Services.CharaData;

public sealed class SharedCharaDataStore : IDisposable
{
    private readonly ILogger<SharedCharaDataStore> _logger;
    private readonly ApiController _apiController;
    private readonly MetaInfoCache _metaInfoCache;
    private readonly PairManager _pairManager;
    private readonly DalamudUtilService _dalamudUtilService;
    private Dictionary<UserData, List<CharaDataMetaInfoExtendedDto>> _sharedWithYouData = [];
    private readonly Lock _stateLock = new();
    private long _revision;
    private long _generation;
    private long _refreshGeneration;
    private long _metadataSequence;
    private long _foregroundRequest;
    private readonly ConcurrentDictionary<string, long> _metadataRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, (long Generation, Task Task)> _backgroundDownloads = new();

#if !DEBUG
    private static readonly TimeSpan CooldownDuration = TimeSpan.FromMinutes(1);
#else
    private static readonly TimeSpan CooldownDuration = TimeSpan.FromSeconds(5);
#endif

    public SharedCharaDataStore(ILogger<SharedCharaDataStore> logger, ApiController apiController,
        MetaInfoCache metaInfoCache, PairManager pairManager, DalamudUtilService dalamudUtilService)
    {
        _logger = logger;
        _apiController = apiController;
        _metaInfoCache = metaInfoCache;
        _pairManager = pairManager;
        _dalamudUtilService = dalamudUtilService;
    }

    public IDictionary<UserData, List<CharaDataMetaInfoExtendedDto>> SharedWithYouData => Volatile.Read(ref _sharedWithYouData);
    public long Revision => Volatile.Read(ref _revision);
    public bool IsMetadataDownloading => MetaInfoDownload.IsRunning || _backgroundDownloads.Values.Any(entry => entry.Generation == Volatile.Read(ref _generation) && !entry.Task.IsCompleted);
    public AsyncOp<List<CharaDataMetaInfoDto>> Download { get; } = new();
    public Cooldown Cooldown { get; } = new();
    public AsyncOp<(string Result, bool Success)> MetaInfoDownload { get; } = new();
    public CharaDataMetaInfoExtendedDto? LastDownloadedMetaInfo { get; private set; }

    public void Reset()
    {
        lock (_stateLock)
        {
            Interlocked.Increment(ref _generation);
            Interlocked.Increment(ref _refreshGeneration);
            _metadataRequests.Clear();
            _sharedWithYouData = [];
            Interlocked.Increment(ref _revision);
            LastDownloadedMetaInfo = null;
            Download.Reset();
            MetaInfoDownload.Reset();
            Cooldown.Clear();
            _metaInfoCache.ReplaceShared([]);
        }
    }

    public async Task GetAllSharedData(CancellationToken token)
    {
        try
        {
            Task request;
            lock (_stateLock)
            {
                if (token.IsCancellationRequested) return;
                var generation = Volatile.Read(ref _generation);
                var refresh = Interlocked.Increment(ref _refreshGeneration);
                var connection = _apiController.BindCharaDataConnection(_apiController.ConnectedServiceUri ?? string.Empty, _apiController.UID);
                bool IsCurrent() => generation == Volatile.Read(ref _generation)
                    && refresh == Volatile.Read(ref _refreshGeneration) && connection.IsCurrent && !token.IsCancellationRequested;
                request = Download.Run(async () =>
                {
                    var result = await connection.GetShared().ConfigureAwait(false);
                    var newData = new Dictionary<UserData, List<CharaDataMetaInfoExtendedDto>>();
                    foreach (var grouping in result.GroupBy(static entry => entry.Uploader))
                    {
                        if (!IsCurrent()) return result;
                        var entries = new List<CharaDataMetaInfoExtendedDto>();
                        foreach (var item in grouping)
                            entries.Add(await CharaDataMetaInfoExtendedDto.Create(item, _dalamudUtilService).ConfigureAwait(false));
                        newData[grouping.Key] = entries;
                    }
                    await Service.RunOnFrameworkAsync(() =>
                    {
                        lock (_stateLock)
                        {
                            if (!IsCurrent()) return;
                            _sharedWithYouData = newData.Where(entry => _pairManager.GetPairByUID(entry.Key.UID)?.IsPaused != true)
                                .ToDictionary();
                            _metaInfoCache.ReplaceShared(_sharedWithYouData.Values.SelectMany(static entries => entries));
                            Interlocked.Increment(ref _revision);
                            Cooldown.Trigger(CooldownDuration);
                        }
                    }).ConfigureAwait(false);
                    return result;
                });
            }
            await request.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not refresh shared character data"); }
    }

    public void DownloadMetaInfo(string importCode, bool store = true)
    {
        lock (_stateLock)
        {
            ApiController.CharaDataConnection connection;
            try { connection = _apiController.BindCharaDataConnection(_apiController.ConnectedServiceUri ?? string.Empty, _apiController.UID); }
            catch (OperationCanceledException)
            {
                if (store)
                {
                    LastDownloadedMetaInfo = null;
                    _ = MetaInfoDownload.Run(() => Task.FromResult(("Character-data connection unavailable.", false)));
                }
                return;
            }
            var generation = Volatile.Read(ref _generation);
            var sequence = Interlocked.Increment(ref _metadataSequence);
            _metadataRequests[importCode] = sequence;
            if (store)
            {
                Volatile.Write(ref _foregroundRequest, sequence);
                LastDownloadedMetaInfo = null;
                _ = MetaInfoDownload.Run(DownloadEntry);
            }
            else
            {
                var task = DownloadEntry();
                _backgroundDownloads[sequence] = (generation, task);
                _ = task.ContinueWith(_ => _backgroundDownloads.TryRemove(sequence, out var ignored),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            async Task<(string Result, bool Success)> DownloadEntry()
            {
                try
                {
                    bool IsCurrent() => generation == Volatile.Read(ref _generation) && connection.IsCurrent
                        && _metadataRequests.TryGetValue(importCode, out var current) && current == sequence;
                    var metaInfo = await connection.GetMetaInfo(importCode).ConfigureAwait(false);
                    if (!IsCurrent()) return ("Character-data connection changed.", false);
                    var extended = metaInfo == null ? null
                        : await CharaDataMetaInfoExtendedDto.Create(metaInfo, _dalamudUtilService).ConfigureAwait(false);
                    await Service.RunOnFrameworkAsync(() =>
                    {
                        lock (_stateLock)
                        {
                            if (!IsCurrent()) return;
                            _metaInfoCache.MarkDownloaded(importCode);
                            if (extended == null)
                            {
                                if (!store)
                                {
                                    _metaInfoCache.StoreFailure(importCode);
                                    _metaInfoCache.Distribute();
                                }
                            }
                            else
                                _metaInfoCache.StoreDownloaded(extended);
                            if (store && sequence == Volatile.Read(ref _foregroundRequest))
                                LastDownloadedMetaInfo = extended;
                        }
                    }).ConfigureAwait(false);
                    return metaInfo == null
                        ? ("Could not find accessible character data for this code.", false) : ("Ok", true);
                }
                catch (OperationCanceledException) { return ("Character-data connection changed.", false); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not download character-data metadata");
                    return ("Could not download character data. Retry the request.", false);
                }
            }
        }
    }

    public IEnumerable<Task> GetKnownTasks()
    {
        Task?[] tasks = [Download.Task, MetaInfoDownload.Task];
        return tasks.Where(task => task is { IsCompleted: false }).Cast<Task>()
            .Concat(_backgroundDownloads.Values.Select(static entry => entry.Task).Where(static task => !task.IsCompleted));
    }

    public void Dispose() => Reset();
}
