using Snowcloak.API.Data;
using Microsoft.Extensions.Logging;
using ElezenTools.Core.Async;
using Snowcloak.Interop.Ipc;
using Snowcloak.PlayerData.Factories;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services;
using Snowcloak.Utils;
using System.Diagnostics;
using ElezenTools.Services;
using ObjectKind = Snowcloak.API.Data.Enum.ObjectKind;

namespace Snowcloak.PlayerData.Handlers;

internal sealed class CharacterReverter
{
    private static readonly long AppearanceSummaryIntervalTicks = Stopwatch.Frequency * 10;

    private readonly PairHandler _handler;
    private readonly ILogger Logger;
    private readonly Pair Pair;
    private readonly PairAppliedState _appliedState;
    private readonly IpcManager _ipcManager;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly BackgroundTaskTracker _backgroundTasks;
    private readonly CancellationTokenSource _runtimeCts;
    private readonly SingleFlightCts _applicationFlight;
    private readonly SingleFlightCts _downloadFlight;
    private readonly SemaphoreSlim _applicationGate;
    private long _lastAppearanceSummaryTimestamp;

    public CharacterReverter(PairHandler handler, ILogger logger, Pair pair, PairAppliedState appliedState,
        IpcManager ipcManager, DalamudUtilService dalamudUtil, GameObjectHandlerFactory gameObjectHandlerFactory,
        BackgroundTaskTracker backgroundTasks, CancellationTokenSource runtimeCts,
        SingleFlightCts applicationFlight, SingleFlightCts downloadFlight, SemaphoreSlim applicationGate)
    {
        _handler = handler;
        Logger = logger;
        Pair = pair;
        _appliedState = appliedState;
        _ipcManager = ipcManager;
        _dalamudUtil = dalamudUtil;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _backgroundTasks = backgroundTasks;
        _runtimeCts = runtimeCts;
        _applicationFlight = applicationFlight;
        _downloadFlight = downloadFlight;
        _applicationGate = applicationGate;
    }

    public nint GetPlayerScopedOptionalCleanupAddress()
    {
        var address = _handler.CharaHandler?.Address ?? nint.Zero;
        if (address != nint.Zero) return address;
        if (_appliedState.LastPlayerScopedOptionalAddress != nint.Zero) return _appliedState.LastPlayerScopedOptionalAddress;
        return _appliedState.LastKnownPlayerAddress;
    }

    public bool HasPlayerScopedOptionalDataToClear()
    {
        var cachedCustomize = _appliedState.CachedData?.CustomizePlusData.TryGetValue(ObjectKind.Player, out var customizePlusData) == true
            ? customizePlusData
            : string.Empty;

        return _appliedState.HasPlayerScopedOptionalDataApplied
            || _appliedState.CustomizeIds.ContainsKey(ObjectKind.Player)
            || !string.IsNullOrEmpty(cachedCustomize)
            || !string.IsNullOrEmpty(_appliedState.CachedData?.HeelsData)
            || !string.IsNullOrEmpty(_appliedState.CachedData?.HonorificData)
            || !string.IsNullOrEmpty(_appliedState.CachedData?.MoodlesData)
            || (_appliedState.CachedData?.StatusDisplaysData.Count ?? 0) > 0
            || !string.IsNullOrEmpty(_appliedState.CachedData?.PetNamesData);
    }

    public void QueueClearPlayerScopedOptionalData(Guid applicationId)
    {
        var address = GetPlayerScopedOptionalCleanupAddress();
        if (!_dalamudUtil.CanReadCharacterObjects || address == nint.Zero || !HasPlayerScopedOptionalDataToClear())
        {
            return;
        }

        _ = _backgroundTasks.Run(async ct =>
        {
            using var scope = Logger.BeginScope("{ApplicationId}", applicationId);
            try
            {
                await _applicationGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!_handler.IsVisible)
                        await ClearPlayerScopedOptionalDataAsync(address, ct).ConfigureAwait(false);
                }
                finally { _applicationGate.Release(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to clear player-scoped optional data for {alias}", Pair.UserData.AliasOrUID);
            }
        }, nameof(QueueClearPlayerScopedOptionalData), _runtimeCts.Token);
    }

    public async Task ClearPlayerScopedOptionalDataAsync(nint address, CancellationToken token)
    {
        if (!_dalamudUtil.CanReadCharacterObjects || address == nint.Zero || !HasPlayerScopedOptionalDataToClear())
        {
            return;
        }

        Logger.LogDebug("Clearing player-scoped optional data for {alias}/{name}", Pair.UserData.AliasOrUID, _handler.PlayerName);
        token.ThrowIfCancellationRequested();
        await _ipcManager.Domains.ReleaseOptionalAsync(Pair.UserData.UID).ConfigureAwait(false);

        if (_appliedState.CachedData?.CommonSyncVersion >= 2)
        {
            _appliedState.HasPlayerScopedOptionalDataApplied = false; _appliedState.LastPlayerScopedOptionalAddress = nint.Zero;
            return;
        }

        token.ThrowIfCancellationRequested();
        if (_appliedState.CustomizeIds.TryGetValue(ObjectKind.Player, out var customizeId))
        {
            _appliedState.CustomizeIds.Remove(ObjectKind.Player);
            if (customizeId != null)
            {
                await RunLiveCleanupAsync(address, () => _ipcManager.CustomizePlus.RevertByIdAsync(customizeId)).ConfigureAwait(false);
            }
            else
            {
                await RunLiveCleanupAsync(address, () => _ipcManager.CustomizePlus.RevertAsync(address)).ConfigureAwait(false);
            }
        }
        else if (_appliedState.CachedData?.CustomizePlusData.TryGetValue(ObjectKind.Player, out var cachedCustomize) == true
            && !string.IsNullOrEmpty(cachedCustomize))
        {
            await RunLiveCleanupAsync(address, () => _ipcManager.CustomizePlus.RevertAsync(address)).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        await RunLiveCleanupAsync(address, () => _ipcManager.Heels.RestoreOffsetForPlayerAsync(address)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await RunLiveCleanupAsync(address, () => _ipcManager.Honorific.ClearTitleAsync(address)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await RunLiveCleanupAsync(address, () => _ipcManager.PetNames.ClearPlayerData(address)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();

        _appliedState.HasPlayerScopedOptionalDataApplied = false;
        _appliedState.LastPlayerScopedOptionalAddress = nint.Zero;
    }

    public void UndoApplication(Guid applicationId = default, bool onlyWhileInvisible = false)
    {
        _ = _backgroundTasks.Run(async ct =>
        {
            if (!onlyWhileInvisible)
            {
                await UndoApplicationAsync(applicationId).ConfigureAwait(false);
                return;
            }

            await _applicationGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!_handler.IsVisible)
                    await UndoApplicationAsync(applicationId, cancelApplication: false).ConfigureAwait(false);
            }
            finally { _applicationGate.Release(); }
        }, nameof(UndoApplication), _runtimeCts.Token);
    }

    public async Task UndoApplicationAsync(Guid applicationId = default, bool cancelApplication = true)
    {
        using var restoreAdmission = Snowcloak.Core.EnvironmentSnapshots.SnapshotExclusion.Enter();
        Logger.LogDebug($"Undoing application of {Pair.UserPair}");
        var name = _handler.PlayerName;
        var optionalCleanupAddress = GetPlayerScopedOptionalCleanupAddress();
        if (applicationId == default)
        {
            applicationId = Guid.NewGuid();
        }

        var operationStarted = Stopwatch.GetTimestamp();
        try
        {
            using var scope = Logger.BeginScope("{ApplicationId}", applicationId);
            if (cancelApplication)
            {
                _applicationFlight.Cancel();
                _downloadFlight.Cancel();
            }
            await _ipcManager.Domains.ReleaseAsync(Pair.UserData.UID).ConfigureAwait(false);

            Logger.LogDebug("Removing Temp Collection for {name} ({user})", name, Pair.UserPair);
            var hadPenumbraCollection = _handler.PenumbraCollection != Guid.Empty;
            if (hadPenumbraCollection)
            {
                await _ipcManager.Penumbra.RemoveTemporaryCollectionAsync(Logger, applicationId, _handler.PenumbraCollection).ConfigureAwait(false);
                _handler.PenumbraCollection = Guid.Empty;
            }

            if (_dalamudUtil.CanReadCharacterObjects && !string.IsNullOrEmpty(name))
            {
                Logger.LogTrace("Restoring state for {name} ({OnlineUser})", name, Pair.UserPair);
                var address = _dalamudUtil.GetPlayerCharacterFromCachedTableByIdent(_handler.PlayerNameHash);
                if (address == nint.Zero)
                {
                    Logger.LogDebug("Restoring Glamourer for {name} ({user})", name, Pair.UserPair);
                    await Service.RunOnFrameworkAsync(() => _appliedState.CachedData?.CommonSyncVersion is not (>= 1) && _dalamudUtil.CanReadCharacterObjects
                        ? _ipcManager.Glamourer.RevertByNameAsync(Logger, name, applicationId)
                        : Task.CompletedTask).ConfigureAwait(false);
                }
                else
                {
                    using var cts = new CancellationTokenSource();
                    cts.CancelAfter(TimeSpan.FromSeconds(60));

                    Logger.LogInformation("CachedData is null {isNull}, contains things: {contains}", _appliedState.CachedData == null, _appliedState.CachedData?.FileReplacements.Any() ?? false);

                    foreach (var objectKind in GetAppliedObjectKinds(_appliedState.CachedData, hadPenumbraCollection))
                    {
                        try
                        {
                            await RevertCustomizationDataAsync(objectKind, name, applicationId, cts.Token).ConfigureAwait(false);
                        }
                        catch (InvalidOperationException ex)
                        {
                            Logger.LogWarning(ex, "Failed disposing player (not present anymore?)");
                            break;
                        }
                    }
                }
            }

            await ClearPlayerScopedOptionalDataAsync(optionalCleanupAddress, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error on undoing application of {name}", name);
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
                Logger.LogWarning("Slow appearance operation {Operation} {ApplicationId}: {TotalMs:F2}ms total",
                    "revert", applicationId, totalMs);
            }
        }
    }

    private static ObjectKind[] GetAppliedObjectKinds(CharacterData? cachedData, bool hadPenumbraCollection)
    {
        HashSet<ObjectKind> kinds = [];
        if (cachedData != null)
        {
            kinds.Add(ObjectKind.Player);
            kinds.UnionWith(cachedData.FileReplacements.Keys);
            kinds.UnionWith(cachedData.GlamourerData.Keys);
            kinds.UnionWith(cachedData.AppearanceData.Keys);
            kinds.UnionWith(cachedData.ResourceData.Keys);
            kinds.UnionWith(cachedData.StatusDisplaysData.Keys);
            kinds.UnionWith(cachedData.CustomizePlusData.Keys);
        }
        else if (hadPenumbraCollection)
        {
            kinds.Add(ObjectKind.Player);
        }

        return kinds.OrderBy(kind => kind == ObjectKind.Player ? 0 : 1)
            .ThenBy(kind => (int)kind)
            .ToArray();
    }

    private async Task RevertCustomizationDataAsync(ObjectKind objectKind, string name, Guid applicationId, CancellationToken cancelToken)
    {
        nint address = await Service.RunOnFrameworkAsync(() => GetLiveRevertAddress(ObjectKind.Player, cancelToken)).ConfigureAwait(false);
        if (address == nint.Zero) return;

        Logger.LogDebug("Reverting all Customization for {alias}/{name} {objectKind}", Pair.UserData.AliasOrUID, name, objectKind);

        if (_appliedState.CachedData?.CommonSyncVersion >= 2)
        {
            if (objectKind == ObjectKind.Player) await ClearPlayerScopedOptionalDataAsync(address, cancelToken).ConfigureAwait(false);
            return;
        }

        if (_appliedState.CustomizeIds.TryGetValue(objectKind, out var customizeId))
        {
            _appliedState.CustomizeIds.Remove(objectKind);
        }

        if (objectKind == ObjectKind.Player)
        {
            using GameObjectHandler tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Player, () => GetLiveRevertAddress(ObjectKind.Player, cancelToken), isWatched: false).ConfigureAwait(false);
            tempHandler.CompareNameAndThrow(name);
            Logger.LogDebug("Restoring Customization and Equipment for {alias}/{name}", Pair.UserData.AliasOrUID, name);
            if (_appliedState.CachedData?.CommonSyncVersion is not (>= 1)) await _ipcManager.Glamourer.RevertAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
            tempHandler.CompareNameAndThrow(name);
            if (_appliedState.CachedData?.CommonSyncVersion is not (>= 1)) await _ipcManager.Penumbra.RedrawAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
            tempHandler.CompareNameAndThrow(name);
            Logger.LogDebug("Restoring Heels for {alias}/{name}", Pair.UserData.AliasOrUID, name);
            await RunLiveCleanupAsync(address, () => _ipcManager.Heels.RestoreOffsetForPlayerAsync(address)).ConfigureAwait(false);
            tempHandler.CompareNameAndThrow(name);
            Logger.LogDebug("Restoring C+ for {alias}/{name}", Pair.UserData.AliasOrUID, name);
            await RunLiveCleanupAsync(address, () => _ipcManager.CustomizePlus.RevertByIdAsync(customizeId)).ConfigureAwait(false);
            tempHandler.CompareNameAndThrow(name);
            Logger.LogDebug("Restoring Honorific for {alias}/{name}", Pair.UserData.AliasOrUID, name);
            await RunLiveCleanupAsync(address, () => _ipcManager.Honorific.ClearTitleAsync(address)).ConfigureAwait(false);
            Logger.LogDebug("Restoring Pet Nicknames for {alias}/{name}", Pair.UserData.AliasOrUID, name);
            await RunLiveCleanupAsync(address, () => _ipcManager.PetNames.ClearPlayerData(address)).ConfigureAwait(false);
            Logger.LogDebug("Restoring Moodles for {alias}/{name}", Pair.UserData.AliasOrUID, name);
            await _ipcManager.Domains.ReleaseOptionalAsync(Pair.UserData.UID).ConfigureAwait(false);
            _appliedState.HasPlayerScopedOptionalDataApplied = false;
            _appliedState.LastPlayerScopedOptionalAddress = nint.Zero;
        }
        else if (objectKind == ObjectKind.MinionOrMount)
        {
            var minionOrMount = await Service.RunOnFrameworkAsync(() => GetLiveRevertAddress(objectKind, cancelToken)).ConfigureAwait(false);
            if (minionOrMount != nint.Zero)
            {
                await RunLiveCleanupAsync(address, () => _ipcManager.CustomizePlus.RevertByIdAsync(customizeId)).ConfigureAwait(false);
                using GameObjectHandler tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.MinionOrMount, () => GetLiveRevertAddress(objectKind, cancelToken), isWatched: false).ConfigureAwait(false);
                if (_appliedState.CachedData?.CommonSyncVersion is not (>= 1)) await _ipcManager.Glamourer.RevertAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
                if (_appliedState.CachedData?.CommonSyncVersion is not (>= 1)) await _ipcManager.Penumbra.RedrawAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
            }
        }
        else if (objectKind == ObjectKind.Pet)
        {
            var pet = await Service.RunOnFrameworkAsync(() => GetLiveRevertAddress(objectKind, cancelToken)).ConfigureAwait(false);
            if (pet != nint.Zero)
            {
                await RunLiveCleanupAsync(address, () => _ipcManager.CustomizePlus.RevertByIdAsync(customizeId)).ConfigureAwait(false);
                using GameObjectHandler tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Pet, () => GetLiveRevertAddress(objectKind, cancelToken), isWatched: false).ConfigureAwait(false);
                if (_appliedState.CachedData?.CommonSyncVersion is not (>= 1)) await _ipcManager.Glamourer.RevertAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
                if (_appliedState.CachedData?.CommonSyncVersion is not (>= 1)) await _ipcManager.Penumbra.RedrawAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
            }
        }
        else if (objectKind == ObjectKind.Companion)
        {
            var companion = await Service.RunOnFrameworkAsync(() => GetLiveRevertAddress(objectKind, cancelToken)).ConfigureAwait(false);
            if (companion != nint.Zero)
            {
                await RunLiveCleanupAsync(address, () => _ipcManager.CustomizePlus.RevertByIdAsync(customizeId)).ConfigureAwait(false);
                using GameObjectHandler tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Companion, () => GetLiveRevertAddress(objectKind, cancelToken), isWatched: false).ConfigureAwait(false);
                if (_appliedState.CachedData?.CommonSyncVersion is not (>= 1)) await _ipcManager.Glamourer.RevertAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
                if (_appliedState.CachedData?.CommonSyncVersion is not (>= 1)) await _ipcManager.Penumbra.RedrawAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RunLiveCleanupAsync(nint expectedPlayerAddress, Func<Task> cleanup)
    {
        await Service.RunOnFrameworkAsync(() =>
            GetLiveRevertAddress(ObjectKind.Player, CancellationToken.None) == expectedPlayerAddress
                && expectedPlayerAddress != nint.Zero
                ? cleanup()
                : Task.CompletedTask).ConfigureAwait(false);
    }

    private nint GetLiveRevertAddress(ObjectKind objectKind, CancellationToken token)
    {
        Service.EnsureOnFramework();
        token.ThrowIfCancellationRequested();
        if (!_dalamudUtil.CanReadCharacterObjects) return nint.Zero;

        var player = _dalamudUtil.GetLivePlayerCharacterFromCachedTableByIdent(_handler.PlayerNameHash);
        if (player == nint.Zero) return nint.Zero;

        var address = objectKind switch
        {
            ObjectKind.Player => player,
            ObjectKind.MinionOrMount => _dalamudUtil.GetMinionOrMount(player),
            ObjectKind.Pet => _dalamudUtil.GetPet(player),
            ObjectKind.Companion => _dalamudUtil.GetCompanion(player),
            _ => nint.Zero,
        };
        return address != nint.Zero && _dalamudUtil.IsGameObjectPresent(address) ? address : nint.Zero;
    }
}
