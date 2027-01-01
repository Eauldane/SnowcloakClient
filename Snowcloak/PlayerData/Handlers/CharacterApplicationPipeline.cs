using Snowcloak.API.Data;
using Microsoft.Extensions.Logging;
using ElezenTools.Core.Async;
using Snowcloak.FileCache;
using Snowcloak.Interop.Ipc;
using Snowcloak.Ipc;
using Snowcloak.PlayerData.Data;
using Snowcloak.PlayerData.Factories;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services;
using Snowcloak.Services.Events;
using Snowcloak.Services.Mediator;
using Snowcloak.Services.ModNullification;
using Snowcloak.Services.Performance;
using Snowcloak.WebAPI.Files;
using System.Collections.Concurrent;
using System.Diagnostics;
using CharacterData = Snowcloak.API.Data.CharacterData;
using ObjectKind = Snowcloak.API.Data.Enum.ObjectKind;

using ElezenTools.Services;

namespace Snowcloak.PlayerData.Handlers;

internal sealed partial class CharacterApplicationPipeline
{
    private static readonly long AppearanceSummaryIntervalTicks = Stopwatch.Frequency * 10;

    private readonly PairHandler _handler;
    private readonly ILogger Logger;
    private readonly SnowMediator Mediator;
    private readonly Pair Pair;
    private readonly PairAppliedState _appliedState;
    private readonly BackgroundTaskTracker _backgroundTasks;
    private readonly CancellationTokenSource _runtimeCts;
    private readonly SingleFlightCts _applicationFlight;
    private readonly SingleFlightCts _downloadFlight;
    private readonly SemaphoreSlim _applicationGate;
    private readonly FileDownloadManager _downloadManager;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly IApplyGameState _gameState;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileCacheManager _fileDbManager;
    private readonly DatabaseService _databaseService;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly ModNullificationService _modNullificationService;
    private readonly ModApplicator _modApplicator;
    private readonly UsageStatisticsService _usageStatisticsService;
    private readonly ApplicationAdmissionController _applicationAdmissionController;
    private long _lastAppearanceSummaryTimestamp;

    public CharacterApplicationPipeline(PairHandler handler, ILogger logger, SnowMediator mediator, Pair pair,
        PairAppliedState appliedState, BackgroundTaskTracker backgroundTasks, CancellationTokenSource runtimeCts,
        SingleFlightCts applicationFlight, SingleFlightCts downloadFlight, SemaphoreSlim applicationGate,
        FileDownloadManager downloadManager, PlayerPerformanceService playerPerformanceService, IpcManager ipcManager,
        IApplyGameState gameState, DalamudUtilService dalamudUtil, FileCacheManager fileDbManager, DatabaseService databaseService,
        GameObjectHandlerFactory gameObjectHandlerFactory, ModNullificationService modNullificationService,
        UsageStatisticsService usageStatisticsService, ApplicationAdmissionController applicationAdmissionController)
    {
        _handler = handler;
        Logger = logger;
        Mediator = mediator;
        Pair = pair;
        _appliedState = appliedState;
        _backgroundTasks = backgroundTasks;
        _runtimeCts = runtimeCts;
        _applicationFlight = applicationFlight;
        _downloadFlight = downloadFlight;
        _applicationGate = applicationGate;
        _downloadManager = downloadManager;
        _playerPerformanceService = playerPerformanceService;
        _gameState = gameState;
        _dalamudUtil = dalamudUtil;
        _fileDbManager = fileDbManager;
        _databaseService = databaseService;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _modNullificationService = modNullificationService;
        _usageStatisticsService = usageStatisticsService;
        _applicationAdmissionController = applicationAdmissionController;
        _modApplicator = new ModApplicator(ipcManager.Penumbra, ipcManager.Glamourer, ipcManager.CustomizePlus,
            ipcManager.Heels, ipcManager.Honorific, ipcManager.Moodles, ipcManager.PetNames, _gameState, ipcManager.Domains);
    }

    public CharacterData FilterReceivedData(CharacterData raw, PairFilterContext context)
    {
        var changedRedirects = new HashSet<ObjectKind>();
        var data = InboundAppearancePolicy.Derive(raw, context, changedRedirects);
        _ = _modNullificationService.Apply(data, context.IsWhitelisted, changedRedirects);
        Snowcloak.Core.Appearance.ResourceProjection.UpdateFiles(data, changedRedirects);
        return data;
    }

    public void DownloadAndApplyCharacter(CharacterData charaData, CharacterDataChangeSet updatedData, int modRecoveryGeneration)
    {
        if (_handler.IsSyncSuppressedForPvP) return;
        if (updatedData.Count == 0)
        {
            LogNothingToUpdate(_handler);
            PublishCachedApplicationState();
            return;
        }

        var updateModdedPaths = updatedData.ContainsAny(PlayerChanges.ModFiles);
        var updateManip = updatedData.ContainsAny(PlayerChanges.ModManip);

        PublishApplicationState(SnowcloakApplicationState.Waiting);

        var downloadScope = _downloadFlight.Begin(_runtimeCts.Token);

        _handler.PendingApplicationTask = DownloadAndApplyCharacterAsync(downloadScope, charaData, updatedData, updateModdedPaths, updateManip, modRecoveryGeneration);
        _ = _backgroundTasks.Track(_handler.PendingApplicationTask, nameof(DownloadAndApplyCharacterAsync));
    }

    private async Task DownloadAndApplyCharacterAsync(SingleFlightCts.Scope downloadScope, CharacterData charaData, CharacterDataChangeSet updatedData,
        bool updateModdedPaths, bool updateManip, int modRecoveryGeneration)
    {
        using var downloadLifetime = downloadScope;
        var downloadToken = downloadScope.Token;

        try
        {
            await DownloadAndApplyCharacterInternalAsync(charaData, updatedData, updateModdedPaths, updateManip,
                modRecoveryGeneration, downloadToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (string.Equals(ex.Message, "FileTransferManager is not initialized", StringComparison.Ordinal))
        {
            _appliedState.RequireModRecovery("file transfers were unavailable");
            LogSkippingDownloadNotInitialized(_handler);
            PublishApplicationState(SnowcloakApplicationState.Failed, "File transfers are not ready.");
        }
        catch (OperationCanceledException) when (downloadToken.IsCancellationRequested)
        {
            LogDetectedCancellation();
        }
        catch (Exception)
        {
            _appliedState.RequireModRecovery("retry after download failed");
            PublishApplicationState(SnowcloakApplicationState.Failed, "The appearance application failed.");
            throw;
        }
        finally
        {
            if (_appliedState.ForceApplyMods && !downloadToken.IsCancellationRequested)
            {
                _handler.ScheduleModRecoveryRetry();
            }
        }
    }

    private async Task DownloadAndApplyCharacterInternalAsync(CharacterData charaData, CharacterDataChangeSet updatedData,
        bool updateModdedPaths, bool updateManip, int modRecoveryGeneration, CancellationToken downloadToken)
    {
        using var restoreAdmission = Snowcloak.Core.EnvironmentSnapshots.SnapshotExclusion.Enter(downloadToken);
        downloadToken = restoreAdmission.Token;
        Dictionary<(string GamePath, string? Hash), string> moddedPaths = [];
        Dictionary<string, long> moddedFileSizes = new(StringComparer.OrdinalIgnoreCase);

        if (_handler.IsSyncSuppressedForPvP) return;

        if (updateModdedPaths)
        {
            Dictionary<string, InstalledResource> installedResources = [];
            List<FileReplacementData> toDownloadReplacements;
            (toDownloadReplacements, moddedPaths, moddedFileSizes) = await CalculateModdedDictionaryAsync(charaData, downloadToken).ConfigureAwait(false);

            if (toDownloadReplacements.Count > 0)
            {
                var priorDownloadTask = _handler.PairDownloadTask;
                if (priorDownloadTask != null)
                {
                    if (!priorDownloadTask.IsCompleted)
                    {
                        LogFinishingPriorDownload(_handler.PlayerName, updatedData);
                        try
                        {
                            await priorDownloadTask.ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!downloadToken.IsCancellationRequested)
                        {
                            LogPriorDownloadCancelled(_handler.PlayerName);
                        }
                    }

                    downloadToken.ThrowIfCancellationRequested();
                    (toDownloadReplacements, moddedPaths, moddedFileSizes) = await CalculateModdedDictionaryAsync(charaData, downloadToken).ConfigureAwait(false);
                }

                installedResources = await _fileDbManager.FindInstalledResourcesAsync(
                    toDownloadReplacements.Select(file => file.Hash), downloadToken).ConfigureAwait(false);
                if (installedResources.Count > 0)
                {
                    (toDownloadReplacements, moddedPaths, moddedFileSizes) = await CalculateModdedDictionaryAsync(charaData, downloadToken, installedResources).ConfigureAwait(false);
                }

                if (toDownloadReplacements.Count > 0)
                {
                    LogDownloadingMissingFiles(_handler.PlayerName, updatedData);
                    PublishApplicationState(SnowcloakApplicationState.Downloading);

                    Mediator.Publish(new EventMessage(new Event(_handler.PlayerName, Pair.UserData, nameof(PairHandler), EventSeverity.Informational,
                        $"Starting download for {toDownloadReplacements.Count} files")));
                    var toDownloadFiles = await _downloadManager.InitiateDownloadList(
                        _handler.CharaHandler!, toDownloadReplacements, downloadToken, revalidateMissing: true, repairContext: new Snowcloak.API.Dto.FileRepair.FileRepairRequest { Context = Snowcloak.API.Dto.FileRepair.FileRepairContext.Appearance, ContextId = Pair.UserData.UID, Audience = Pair.FileRepairAudience }).ConfigureAwait(false);

                    if (!_playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(_handler, charaData, toDownloadFiles, installedResources, affect: true))
                    {
                        PublishApplicationState(SnowcloakApplicationState.Blocked, "Blocked by performance limits.");
                        return;
                    }

                    _handler.PairDownloadTask = Task.Run(async () => await _downloadManager.DownloadFiles(_handler.CharaHandler!, toDownloadReplacements, downloadToken, Pair.UserData.UID).ConfigureAwait(false));

                    await _handler.PairDownloadTask.ConfigureAwait(false);

                    if (downloadToken.IsCancellationRequested)
                    {
                        LogDetectedCancellation();
                        return;
                    }

                    (toDownloadReplacements, moddedPaths, moddedFileSizes) = await CalculateModdedDictionaryAsync(charaData, downloadToken, installedResources).ConfigureAwait(false);
                    var blockingReplacements = toDownloadReplacements
                        .Where(replacement => !_downloadManager.IsHashForbidden(replacement.Hash))
                        .ToList();
                    if (blockingReplacements.Count > 0)
                    {
                        var missingCount = blockingReplacements
                            .Select(replacement => replacement.Hash)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Count();
                        LogDeferringIncompleteDownload(Logger, _handler.PlayerName, missingCount);
                        Mediator.Publish(new EventMessage(new Event(_handler.PlayerName, Pair.UserData, nameof(PairHandler),
                            EventSeverity.Warning, $"Deferring appearance application: {missingCount} required files are unavailable")));
                        _appliedState.RequireModRecovery("retry after missing files");
                        PublishApplicationState(SnowcloakApplicationState.Failed,
                            $"Waiting for {missingCount} required file(s) to become available.");
                        _handler.ScheduleModRecoveryRetry();
                        return;
                    }
                }
            }

            if (!await _playerPerformanceService.CheckBothThresholds(_handler, charaData, installedResources).ConfigureAwait(false))
            {
                PublishApplicationState(SnowcloakApplicationState.Blocked, "Blocked by performance limits.");
                return;
            }
        }

        downloadToken.ThrowIfCancellationRequested();

        _applicationFlight.Cancel();
        PublishApplicationState(SnowcloakApplicationState.Waiting, "Waiting for an application slot.");
        await _applicationAdmissionController.WaitForSlotAsync(Pair, updatedData.ContainsAny(PlayerChanges.ForcedRedraw), downloadToken).ConfigureAwait(false);
        await _applicationGate.WaitAsync(downloadToken).ConfigureAwait(false);
        try
        {
            if (downloadToken.IsCancellationRequested || _handler.IsSyncSuppressedForPvP) return;

            using var appScope = _applicationFlight.Begin(_runtimeCts.Token);
            var token = appScope.Token;

            PublishApplicationState(SnowcloakApplicationState.Applying);
            _handler.ApplicationTask = ApplyCharacterDataAsync(charaData, updatedData, updateModdedPaths, updateManip,
                moddedPaths, moddedFileSizes, modRecoveryGeneration, token);
            _ = _backgroundTasks.Track(_handler.ApplicationTask, nameof(ApplyCharacterDataAsync));
            await _handler.ApplicationTask.ConfigureAwait(false);
        }
        finally
        {
            _applicationGate.Release();
        }
    }

    private async Task ApplyCharacterDataAsync(CharacterData charaData, CharacterDataChangeSet updatedData, bool updateModdedPaths, bool updateManip,
        Dictionary<(string GamePath, string? Hash), string> moddedPaths, Dictionary<string, long> moddedFileSizes,
        int modRecoveryGeneration, CancellationToken token)
    {
        _handler.ApplicationId = Guid.NewGuid();
        using var appScope = Logger.BeginScope("{ApplicationId}", _handler.ApplicationId);
        var operationStarted = Stopwatch.GetTimestamp();
        double modApplicationMs = 0;
        double customizationMs = 0;
        try
        {
            LogStartingApplicationTask(_handler);

            var handler = _handler.CharaHandler;
            if (handler == null)
                throw new InvalidOperationException("The target character is no longer available.");

            async Task<(ushort Index, nint Address, ulong GameObjectId)?> TryGetObjectIdentityAsync()
            {
                try
                {
                    return await Service.RunOnFrameworkAsync(() => ResolvePlayerIdentity(handler)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is NullReferenceException or AccessViolationException)
                {
                    LogFailedResolveObjectIndex(ex, handler);
                    return null;
                }
            }

            var identity = await TryGetObjectIdentityAsync().ConfigureAwait(false)
                ?? throw new InvalidOperationException("The target character is no longer available.");
            token.ThrowIfCancellationRequested();
            _appliedState.LastKnownPlayerAddress = identity.Address;
            Dictionary<string, string> paths = [];
            long totalBytes = -1;
            if (updateModdedPaths)
            {
                (paths, totalBytes) = await Task.Run(() =>
                {
                    var resolved = charaData.CommonSyncVersion >= 1
                        ? moddedPaths.Where(pair => pair.Key.Hash != null).GroupBy(pair => pair.Key.Hash!, StringComparer.Ordinal)
                            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal)
                        : moddedPaths.ToDictionary(pair => pair.Key.GamePath, pair => pair.Value, StringComparer.Ordinal);
                    long total = -1;
                    foreach (var path in moddedPaths.Values.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!moddedFileSizes.TryGetValue(path, out var length))
                        {
                            var info = new FileInfo(path);
                            if (!info.Exists) continue;
                            length = info.Length;
                        }
                        total = Math.Max(0, total) + length;
                    }
                    return (resolved, total);
                }, token).ConfigureAwait(false);
            }
            bool applied;
            var modApplicationStarted = Stopwatch.GetTimestamp();
            try
            {
                applied = await _modApplicator.ApplyModsAsync(Logger, _handler, handler, Pair.UserData.UID,
                    async () => await TryGetObjectIdentityAsync().ConfigureAwait(false) == identity ? identity : null,
                    _handler.ApplicationId, updateModdedPaths, updateManip, paths, charaData.ManipulationData, token, charaData).ConfigureAwait(false);
            }
            finally
            {
                modApplicationMs = Stopwatch.GetElapsedTime(modApplicationStarted).TotalMilliseconds;
            }
            if (!applied)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                _appliedState.RequireModRecovery("target was unavailable");
                PublishApplicationState(SnowcloakApplicationState.Failed, "A required appearance integration rejected the application.");
                return;
            }

            if (updateModdedPaths) _handler.LastAppliedDataBytes = totalBytes;

            if (await TryGetObjectIdentityAsync().ConfigureAwait(false) != identity)
                throw new InvalidOperationException("The target character changed during application.");
            token.ThrowIfCancellationRequested();

            var unsupportedAppearances = _appliedState.UnsupportedAppearances;
            var customizationStarted = Stopwatch.GetTimestamp();
            try
            {
                foreach (var kind in updatedData)
                {
                    var (attempted, unsupportedReason) = await ApplyCustomizationDataAsync(_handler.ApplicationId, kind,
                        updatedData.RedrawReason(kind.Key), charaData, handler, identity, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (unsupportedReason != null)
                    {
                        Logger.LogWarning("Skipping unsupported appearance for {Kind}: {Reason}", kind.Key, unsupportedReason);
                        unsupportedAppearances = unsupportedAppearances.SetItem(kind.Key, unsupportedReason);
                    }
                    else if ((attempted && kind.Value.Contains(PlayerChanges.Appearance)) || !charaData.AppearanceData.ContainsKey(kind.Key))
                    {
                        unsupportedAppearances = unsupportedAppearances.Remove(kind.Key);
                    }
                }
            }
            finally
            {
                customizationMs = Stopwatch.GetElapsedTime(customizationStarted).TotalMilliseconds;
            }

            if (await TryGetObjectIdentityAsync().ConfigureAwait(false) != identity)
                throw new InvalidOperationException("The target character changed during application.");
            token.ThrowIfCancellationRequested();

            // Keep forced Penumbra recovery armed through download, admission and every IPC
            // mutation. Only the generation that planned a fully committed application may clear it.
            if (_appliedState.CompleteModRecovery(modRecoveryGeneration))
            {
                _handler.ResetModRecoveryRetry();
            }
            _appliedState.UnsupportedAppearances = unsupportedAppearances;
            _appliedState.CachedData = charaData;
            if (updateModdedPaths)
            {
                _usageStatisticsService.RecordAppliedLoad(Pair.LastAppliedApproximateVRAMBytes, Pair.LastAppliedDataTris, _handler.LastAppliedDataBytes);
            }
            Mediator.Publish(new PairDataAppliedMessage(Pair.UserData.UID, charaData));
            if (unsupportedAppearances.IsEmpty)
                Mediator.Publish(new PairApplicationCompletedMessage(Pair.UserData.UID, charaData));
            else
                PublishCachedApplicationState();

            LogApplicationFinished();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            LogDetectedCancellation();
        }
        catch (Exception ex)
        {
            _appliedState.RequireModRecovery(ex switch
            {
                DrawTimeoutException draw => $"retry after {draw.Timeout.TotalSeconds:g}s draw timeout",
                TimeoutException => "retry after provider timeout",
                _ => "retry after application failed"
            });
            var handler = _handler.CharaHandler;
            if (handler == null || handler.Address == nint.Zero)
            {
                _handler.RearmVisibilityTracking();
                _handler.IsVisible = false;
                PublishApplicationState(SnowcloakApplicationState.Idle);
                LogPlayerTurnedNull(ex);
            }
            else
            {
                PublishApplicationState(SnowcloakApplicationState.Failed, "The appearance application failed.");
                LogApplicationFailed(ex);
            }
        }
        finally
        {
            var totalMs = Stopwatch.GetElapsedTime(operationStarted).TotalMilliseconds;
            var now = Stopwatch.GetTimestamp();
            var previous = Volatile.Read(ref _lastAppearanceSummaryTimestamp);
            if (totalMs >= 50
                && now - previous >= AppearanceSummaryIntervalTicks
                && Interlocked.CompareExchange(ref _lastAppearanceSummaryTimestamp, now, previous) == previous)
            {
                LogSlowAppearanceOperation(Logger, _handler.ApplicationId, "apply", totalMs, modApplicationMs, customizationMs);
            }
        }
    }

    private void PublishApplicationState(SnowcloakApplicationState state, string? reason = null)
        => Mediator.Publish(new PairApplicationStateChangedMessage(Pair.UserData.UID, state, reason));

    internal void PublishCachedApplicationState()
    {
        var unsupported = _appliedState.UnsupportedAppearances;
        if (unsupported.IsEmpty)
            PublishApplicationState(SnowcloakApplicationState.Applied);
        else
            PublishApplicationState(SnowcloakApplicationState.Failed, string.Join(" ", unsupported.Values.Distinct(StringComparer.Ordinal)));
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Slow appearance operation {Operation} {ApplicationId}: {TotalMs:F2}ms total, {ModApplicationMs:F2}ms collection/mod/redraw stage, {CustomizationMs:F2}ms customization stage")]
    private static partial void LogSlowAppearanceOperation(ILogger logger, Guid applicationId, string operation,
        double totalMs, double modApplicationMs, double customizationMs);

    private (ushort Index, nint Address, ulong GameObjectId)? ResolvePlayerIdentity(GameObjectHandler handler)
    {
        if (!_dalamudUtil.CanReadCharacterObjects || handler != _handler.CharaHandler || handler.Address == nint.Zero)
            return null;

        var address = _dalamudUtil.GetLivePlayerCharacterFromCachedTableByIdent(_handler.PlayerNameHash);
        if (address != handler.Address || handler.GetGameObject() is not { ObjectIndex: < ushort.MaxValue } actor)
            return null;

        return (actor.ObjectIndex, actor.Address, actor.GameObjectId);
    }

    private async Task<(bool Attempted, string? UnsupportedReason)> ApplyCustomizationDataAsync(Guid applicationId,
        KeyValuePair<ObjectKind, IReadOnlyList<PlayerChanges>> changes, string? redrawReason, CharacterData charaData, GameObjectHandler player,
        (ushort Index, nint Address, ulong GameObjectId) identity, CancellationToken token)
    {
        nint ResolveRelatedAddress(Func<nint, nint> getAddress)
            => ResolvePlayerIdentity(player) == identity ? getAddress(identity.Address) : nint.Zero;

        var handler = changes.Key switch
        {
            ObjectKind.Player => player,
            ObjectKind.Companion => await _gameObjectHandlerFactory.Create(changes.Key, () => ResolveRelatedAddress(_gameState.GetCompanion), isWatched: false).ConfigureAwait(false),
            ObjectKind.MinionOrMount => await _gameObjectHandlerFactory.Create(changes.Key, () => ResolveRelatedAddress(_gameState.GetMinionOrMount), isWatched: false).ConfigureAwait(false),
            ObjectKind.Pet => await _gameObjectHandlerFactory.Create(changes.Key, () => ResolveRelatedAddress(_gameState.GetPet), isWatched: false).ConfigureAwait(false),
            _ => throw new NotSupportedException("ObjectKind not supported: " + changes.Key)
        };

        try
        {
            if (handler.Address == nint.Zero)
            {
                if (handler == player)
                    throw new InvalidOperationException("The target character is no longer available.");
                return default;
            }

            Action? onRedraw = redrawReason == null ? null : () => _handler.LogRedraw(changes.Key, redrawReason);
            var unsupportedReason = await _modApplicator.ApplyKindAsync(Logger, handler, changes.Key, changes.Value,
                charaData, _appliedState, applicationId, onRedraw, token).ConfigureAwait(false);
            return (true, unsupportedReason);
        }
        finally
        {
            if (handler != player) handler.Dispose();
        }
    }

    private Task<(List<FileReplacementData> Missing, Dictionary<(string GamePath, string? Hash), string> Paths, Dictionary<string, long> Sizes)>
        CalculateModdedDictionaryAsync(CharacterData charaData, CancellationToken token, IReadOnlyDictionary<string, InstalledResource>? installedResources = null)
        => Task.Run(() => CalculateModdedDictionary(charaData, token, installedResources), token);

    private (List<FileReplacementData>, Dictionary<(string GamePath, string? Hash), string>, Dictionary<string, long>)
        CalculateModdedDictionary(CharacterData charaData, CancellationToken token, IReadOnlyDictionary<string, InstalledResource>? installedResources)
    {
        Stopwatch st = Stopwatch.StartNew();
        ConcurrentBag<FileReplacementData> missingFiles = [];
        Dictionary<(string GamePath, string? Hash), string> moddedDictionary;
        Dictionary<string, long> moddedFileSizes;
        ConcurrentDictionary<(string GamePath, string? Hash), string> outputDict = new();
        ConcurrentDictionary<string, long> sizeByPath = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            var replacementList = charaData.FileReplacements.SelectMany(k => k.Value.Where(v => string.IsNullOrEmpty(v.FileSwapPath))).ToList();
            Parallel.ForEach(replacementList, new ParallelOptions()
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = 4
            },
            (item) =>
            {
                token.ThrowIfCancellationRequested();
                var fileCache = _fileDbManager.GetFileCacheByHash(item.Hash, preferSubst: true);
                var path = fileCache?.ResolvedFilepath;
                var size = fileCache?.Size;
                if (fileCache != null && string.IsNullOrEmpty(Path.GetExtension(path)))
                {
                    var migrated = _fileDbManager.MigrateFileHashToExtension(fileCache, SupportedFileTypes.GetCacheExtension(item.GamePaths));
                    path = migrated.ResolvedFilepath;
                    size = migrated.Size;
                }
                if (path == null && installedResources?.TryGetValue(item.Hash, out var installed) == true && installed.IsCurrent())
                {
                    path = installed.Path;
                    size = installed.Size;
                }
                if (path == null)
                {
                    LogMissingFile(item.Hash);
                    missingFiles.Add(item);
                    return;
                }

                _databaseService.RecordFileSeen(Pair.UserData.UID, item.Hash, DateTime.UtcNow);
                if (size is >= 0) sizeByPath[path] = size.Value;
                foreach (var gamePath in item.GamePaths)
                {
                    outputDict[(gamePath, item.Hash)] = path;
                }
            });

            moddedDictionary = outputDict.ToDictionary(k => k.Key, k => k.Value);
            moddedFileSizes = sizeByPath.ToDictionary(k => k.Key, k => k.Value, StringComparer.OrdinalIgnoreCase);

            foreach (var item in charaData.FileReplacements.SelectMany(k => k.Value.Where(v => !string.IsNullOrEmpty(v.FileSwapPath))).ToList())
            {
                foreach (var gamePath in item.GamePaths)
                {
                    LogAddingFileSwap(gamePath, item.FileSwapPath);
                    moddedDictionary[(gamePath, null)] = item.FileSwapPath;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogCalcReplacementsError(ex);
            throw;
        }
        st.Stop();
        LogModdedPathsCalculated(st.ElapsedMilliseconds, missingFiles.Count, moddedDictionary.Keys.Count);
        return ([.. missingFiles], moddedDictionary, moddedFileSizes);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Nothing to update for {obj}")]
    private partial void LogNothingToUpdate(object obj);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipping download for {obj} because file transfers are not initialized yet")]
    private partial void LogSkippingDownloadNotInitialized(object obj);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Finishing prior running download task for player {name}, {kind}")]
    private partial void LogFinishingPriorDownload(string? name, object kind);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Prior download was cancelled; continuing latest application for player {name}")]
    private partial void LogPriorDownloadCancelled(string? name);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Downloading missing files for player {name}, {kind}")]
    private partial void LogDownloadingMissingFiles(string? name, object kind);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Detected cancellation")]
    private partial void LogDetectedCancellation();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Starting application task for {obj}")]
    private partial void LogStartingApplicationTask(object obj);

    [LoggerMessage(Level = LogLevel.Information, Message = "Failed to resolve object index for {handler}")]
    private partial void LogFailedResolveObjectIndex(Exception ex, object handler);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Application finished")]
    private partial void LogApplicationFinished();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Player turned null during application")]
    private partial void LogPlayerTurnedNull(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Application failed")]
    private partial void LogApplicationFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Missing file: {hash}")]
    private partial void LogMissingFile(string hash);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Deferring appearance application for {Player}: {MissingCount} required files remain unavailable after download")]
    private static partial void LogDeferringIncompleteDownload(ILogger logger, string? player, int missingCount);

    [LoggerMessage(Level = LogLevel.Trace, Message = "Adding file swap for {path}: {fileSwap}")]
    private partial void LogAddingFileSwap(string path, string fileSwap);

    [LoggerMessage(Level = LogLevel.Error, Message = "Something went wrong during calculation replacements")]
    private partial void LogCalcReplacementsError(Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "ModdedPaths calculated in {time}ms, missing files: {count}, total files: {total}")]
    private partial void LogModdedPathsCalculated(long time, int count, int total);
}
