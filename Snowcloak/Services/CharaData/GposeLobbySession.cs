using ElezenTools.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Data;
using Snowcloak.API.Dto.CharaData;
using Snowcloak.Core.CharaData;
using Snowcloak.Core.Scheduling;
using Snowcloak.Game.Scheduling;
using Snowcloak.Interop;
using Snowcloak.Interop.Ipc;
using Snowcloak.Services.CharaData.Models;
using Snowcloak.Services.Mediator;
using Snowcloak.Utils;
using Snowcloak.WebAPI;
using System.Collections.Concurrent;

namespace Snowcloak.Services.CharaData;

public sealed class GposeLobbySession : DisposableMediatorSubscriberBase, IAsyncDisposable
{
    private readonly ApiController _apiController;
    private readonly CommonSyncDomains _domains;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly CharaDataFileHandler _charaDataFileHandler;
    private readonly CharaDataManager _charaDataManager;
    private readonly GposePoseSync _poseSync;
    private readonly GposeWorldSync _worldSync;
    private readonly BackgroundTaskTracker _backgroundTasks;
    private readonly ConcurrentDictionary<string, GposeLobbyUserData> _usersInLobby = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _charaDataCreationSemaphore = new(1, 1);
    private readonly SemaphoreSlim _charaDataSpawnSemaphore = new(1, 1);
    private readonly IFrameTickHandle _tick;
    private readonly IFrameTickHandle _cutsceneTick;
    private (CharacterData ApiData, CharaDataDownloadDto Dto)? _lastCreatedCharaData;
    private CancellationTokenSource? _lobbyCts;
    private CancellationToken _lobbyToken = new(canceled: true);
    private int _disposed;
    private readonly object _lobbyStateGate = new();
    private int _lobbyOperationRunning;
    private int _rejoinRequested;
    private long _connectionVersion;
    private long _membershipRevision;
    private LobbyOperation _retryOperation;
    private string? _retryLobbyId;

    private enum LobbyOperation { None, Create, Join, Rejoin, Leave, LeaveLocally }


    public GposeLobbySession(ILogger<GposeLobbySession> logger, SnowMediator mediator,
        ApiController apiController, CommonSyncDomains domains, DalamudUtilService dalamudUtil, VfxSpawnManager vfxSpawnManager,
        CharaDataFileHandler charaDataFileHandler, CharaDataManager charaDataManager, IFrameScheduler frameScheduler) : base(logger, mediator)
    {
        _apiController = apiController; _domains = domains;
        _dalamudUtil = dalamudUtil;
        _charaDataFileHandler = charaDataFileHandler;
        _charaDataManager = charaDataManager;
        _backgroundTasks = new BackgroundTaskTracker(logger);
        _poseSync = new GposePoseSync(logger, this, domains, dalamudUtil, apiController);
        _worldSync = new GposeWorldSync(logger, this, domains, dalamudUtil, apiController, vfxSpawnManager);

        _tick = frameScheduler.Register("GposeLobbySession", TickInterval.EveryFrame, TickPriority.Low, OnFrameworkUpdate,
            FrameGates.Dead, FrameGates.Zoning, FrameGates.Cutscene);
        _cutsceneTick = frameScheduler.RegisterGated("GposeLobbySessionCutscene", TickInterval.EveryFrame, TickPriority.Low, OnCutsceneFrameworkUpdate,
            [FrameGates.Dead], [FrameGates.Cutscene]);

        Mediator.Subscribe<GposeLobbyUserJoin>(this, msg => OnUserJoinLobby(msg.UserData));
        Mediator.Subscribe<GPoseLobbyUserLeave>(this, msg => OnUserLeaveLobby(msg.UserData));
        Mediator.Subscribe<GPoseLobbyReceiveCharaData>(this, msg => OnReceiveCharaData(msg.CharaDataDownloadDto));
        Mediator.Subscribe<GPoseLobbyReceivePoseData>(this, msg => _poseSync.OnReceivePose(msg.UserData, msg.PoseData));
        Mediator.Subscribe<GPoseLobbyReceiveWorldData>(this, msg => _worldSync.OnReceiveWorld(msg.UserData, msg.WorldData));
        Mediator.Subscribe<ConnectedMessage>(this, _ => OnConnected());
        Mediator.Subscribe<DisconnectedMessage>(this, _ => OnConnectionLost());
        Mediator.Subscribe<ConnectionLostMessage>(this, _ => OnConnectionLost());
        Mediator.Subscribe<HubReconnectingMessage>(this, _ => OnConnectionLost());
        Mediator.Subscribe<GposeStartMessage>(this, _ => OnEnterGpose());
        Mediator.Subscribe<GposeEndMessage>(this, _ => OnExitGpose());
        Mediator.Subscribe<CommonSyncProviderSelectionChangedMessage>(this, _ => RefreshGposeProvider());
        Mediator.Subscribe<IpcStatusChangedMessage>(this, msg =>
        {
            if (msg.Status.Name is "Brio" or IpcCallerKtisis.Name) RefreshGposeProvider();
        });
    }

    public string? CurrentGPoseLobbyId { get; private set; }
    public string? LastGPoseLobbyId { get; private set; }
    public string? LobbyError { get; private set; }
    public bool IsLobbyOperationRunning => Volatile.Read(ref _lobbyOperationRunning) != 0;
    public bool LobbyNeedsRecovery { get; private set; }
    public bool IsLobbyReady => !string.IsNullOrEmpty(CurrentGPoseLobbyId) && !LobbyNeedsRecovery;
    public bool CanRetryLobbyOperation => _retryOperation != LobbyOperation.None;
    internal bool PoseSyncAvailable => _domains.GposeTogetherAvailable;
    internal bool UsesKtisis => _domains.UsesKtisisForGposeTogether;

    public IEnumerable<GposeLobbyUserData> UsersInLobby => _usersInLobby.Values;

    internal IEnumerable<GposeLobbyUserData> Members => _usersInLobby.Values;
    internal bool IsInLobby => IsLobbyReady;
    internal bool HasMembers => !_usersInLobby.IsEmpty;
    internal bool TryGetUser(UserData user, out GposeLobbyUserData member)
    {
        lock (_lobbyStateGate)
        {
            if (_usersInLobby.TryGetValue(user.UID, out member!)) return true;
            if (LobbyNeedsRecovery && !string.IsNullOrEmpty(CurrentGPoseLobbyId)
                && !string.Equals(user.UID, _apiController.UID, StringComparison.Ordinal))
            {
                member = new GposeLobbyUserData(user);
                _usersInLobby[user.UID] = member;
                _membershipRevision++;
                return true;
            }
            return false;
        }
    }

    public GposeLocationMatch IsOnSameMapAndServer(GposeLobbyUserData member)
    {
        ArgumentNullException.ThrowIfNull(member);
        return GposeLocationComparison.Compare(member.WorldData?.LocationInfo, _worldSync.OwnWorldData?.LocationInfo);
    }

    public void CreateNewLobby() => RunLobbyOperation(LobbyOperation.Create);

    public void JoinGPoseLobby(string joinLobbyId) => RunLobbyOperation(LobbyOperation.Join, joinLobbyId.Trim());

    public void LeaveGPoseLobby() => RunLobbyOperation(LobbyOperation.Leave, CurrentGPoseLobbyId);

    public void LeaveGPoseLobbyLocally()
    {
        if (!_apiController.IsConnected)
            RunLobbyOperation(LobbyOperation.LeaveLocally, CurrentGPoseLobbyId);
    }

    public void RetryLobbyOperation()
    {
        if (_retryOperation != LobbyOperation.None)
            RunLobbyOperation(_retryOperation, _retryLobbyId);
    }

    private void RunLobbyOperation(LobbyOperation operation, string? lobbyId = null)
    {
        if (_disposed != 0 || _backgroundTasks.IsStopping
            || Interlocked.CompareExchange(ref _lobbyOperationRunning, 1, 0) != 0)
            return;

        _retryOperation = operation;
        _retryLobbyId = lobbyId;
        LobbyError = null;
        if (operation == LobbyOperation.Join)
            LastGPoseLobbyId = lobbyId;
        var version = Volatile.Read(ref _connectionVersion);
        _ = _backgroundTasks.Run(() => ExecuteLobbyOperation(operation, lobbyId, version), nameof(RunLobbyOperation));
    }

    private async Task ExecuteLobbyOperation(LobbyOperation operation, string? lobbyId, long version)
    {
        try
        {
            lock (_lobbyStateGate)
            {
                EnsureLobbyOperationCurrent(version);
                LobbyNeedsRecovery = true;
                EndLobby();
            }

            if (operation is LobbyOperation.Leave or LobbyOperation.LeaveLocally)
            {
                if (operation == LobbyOperation.Leave && !await _apiController.GposeLobbyLeave().ConfigureAwait(false))
                    throw new InvalidOperationException("The server did not accept the lobby leave request.");
                lock (_lobbyStateGate)
                {
                    EnsureLobbyOperationCurrent(version);
                    LastGPoseLobbyId = lobbyId;
                    ClearLobbyState(revertCharas: true);
                    LobbyNeedsRecovery = false;
                    _retryOperation = LobbyOperation.None;
                }
                await ReleaseLobbyActors().ConfigureAwait(false);
                return;
            }

            if (operation == LobbyOperation.Create)
            {
                lobbyId = await _apiController.GposeLobbyCreate().ConfigureAwait(false);
                if (string.IsNullOrEmpty(lobbyId))
                    throw new InvalidOperationException("The server did not create a lobby.");
                _retryLobbyId = lobbyId;
                _retryOperation = LobbyOperation.Rejoin;
                LastGPoseLobbyId = lobbyId;
            }

            await RestoreLobby(lobbyId!, version).ConfigureAwait(false);
            _retryOperation = LobbyOperation.None;
            foreach (var member in Members)
                if (member.CharaData is { } data)
                    OnReceiveCharaData(data);
            try
            {
                await PushCharacterDownloadDto().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Joined GPose lobby but could not prepare character data");
                LobbyError = "Joined lobby but character data could not be sent";
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "GPose lobby operation failed: {operation}", operation);
            if (_disposed == 0)
                LobbyError = ex is HubException ? ex.Message : "Lobby request failed.";
        }
        finally
        {
            bool rejoin;
            lock (_lobbyStateGate)
            {
                Volatile.Write(ref _lobbyOperationRunning, 0);
                rejoin = Interlocked.Exchange(ref _rejoinRequested, 0) != 0 && _disposed == 0;
            }
            if (rejoin) OnConnected();
        }
    }

    private async Task RestoreLobby(string lobbyId, long version)
    {
        while (true)
        {
            EnsureLobbyOperationCurrent(version);
            var revision = Volatile.Read(ref _membershipRevision);
            var members = await _apiController.GposeLobbyRejoin(lobbyId).ConfigureAwait(false);
            EnsureLobbyOperationCurrent(version);
            if (members.Count == 0)
            {
                members = await _apiController.GposeLobbyJoin(lobbyId).ConfigureAwait(false);
                EnsureLobbyOperationCurrent(version);
            }

            if (!string.Equals(CurrentGPoseLobbyId, lobbyId, StringComparison.Ordinal))
            {
                lock (_lobbyStateGate)
                {
                    EnsureLobbyOperationCurrent(version);
                    ClearLobbyState(revertCharas: false);
                    CurrentGPoseLobbyId = lobbyId;
                    ReconcileMembers(members);
                }
                await ReleaseLobbyActors().ConfigureAwait(false);
                continue;
            }

            lock (_lobbyStateGate)
            {
                EnsureLobbyOperationCurrent(version);
                if (revision != _membershipRevision)
                    continue;
                ReconcileMembers(members);
                BeginLobby();
                LobbyNeedsRecovery = false;
                LastGPoseLobbyId = string.Empty;
                ForceResendOwnData();
                return;
            }
        }
    }

    private void EnsureLobbyOperationCurrent(long version)
    {
        if (_disposed != 0 || version != Volatile.Read(ref _connectionVersion))
            throw new OperationCanceledException("Connection changed during the lobby request.");
    }

    private async Task ReleaseLobbyActors()
    {
        try { await _domains.ReleaseGposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { Logger.LogWarning(ex, "Failed to release GPose lobby actors"); }
    }

    public async Task PushCharacterDownloadDto()
    {
        if (!IsInLobby) return;
        var lobbyId = CurrentGPoseLobbyId!;
        var token = _lobbyToken;
        var dto = await BuildOwnCharaData(lobbyId).ConfigureAwait(false);
        if (dto == null || token.IsCancellationRequested || !IsInLobby || !string.Equals(lobbyId, CurrentGPoseLobbyId, StringComparison.Ordinal)) return;

        ForceResendOwnData();
        await _apiController.GposeLobbyPushCharacterData(dto).ConfigureAwait(false);
    }

    public async Task ApplyCharaData(GposeLobbyUserData member)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (member.CharaData == null || member.Address == nint.Zero || string.IsNullOrEmpty(member.AssociatedCharaName))
            return;

        await _charaDataCreationSemaphore.WaitAsync(_lobbyToken).ConfigureAwait(false);
        member.BeginCharacterDataUpdate();
        try
        {
            await _charaDataManager.ApplyCharaData(member.CharaData!, member.AssociatedCharaName).ConfigureAwait(false);
            member.LastAppliedCharaDataDate = member.CharaData.UpdatedDate;
        }
        finally
        {
            member.EndCharacterDataUpdate();
            _charaDataCreationSemaphore.Release();
        }
    }

    public async Task SpawnAndApplyData(GposeLobbyUserData member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var charaData = member.CharaData;
        if (charaData == null || !_domains.GposeActorsAvailable)
            return;

        await _charaDataSpawnSemaphore.WaitAsync(_lobbyToken).ConfigureAwait(false);
        member.BeginCharacterDataUpdate();
        try
        {
            var chara = await _charaDataManager.SpawnAndApplyData(charaData).ConfigureAwait(false);
            if (chara == null) return;
            member.HandledChara = chara;
            member.AssociatedCharaName = chara.Name;
            member.LastAppliedCharaDataDate = charaData.UpdatedDate;
        }
        finally
        {
            member.EndCharacterDataUpdate();
            _charaDataSpawnSemaphore.Release();
        }
    }

    private void OnConnectionLost()
    {
        lock (_lobbyStateGate)
        {
            Interlocked.Increment(ref _connectionVersion);
            if (!string.IsNullOrEmpty(CurrentGPoseLobbyId) || IsLobbyOperationRunning)
            {
                LobbyNeedsRecovery = true;
                EndLobby();
            }
        }
    }

    private void OnConnected()
    {
        lock (_lobbyStateGate)
        {
            if (IsLobbyOperationRunning)
            {
                Interlocked.Exchange(ref _rejoinRequested, 1);
                return;
            }
            if (_retryOperation is LobbyOperation.Leave or LobbyOperation.Join or LobbyOperation.Rejoin)
                RetryLobbyOperation();
            else if (!string.IsNullOrEmpty(CurrentGPoseLobbyId))
                RunLobbyOperation(LobbyOperation.Rejoin, CurrentGPoseLobbyId);
        }
    }

    private void ReconcileMembers(IReadOnlyList<UserData> members)
    {
        var incoming = new HashSet<string>(members.Select(u => u.UID), StringComparer.Ordinal);

        foreach (var uid in _usersInLobby.Keys.ToList())
        {
            if (incoming.Contains(uid)) continue;
            if (_usersInLobby.TryRemove(uid, out var gone))
            {
                _ = _backgroundTasks.Run(() => _domains.ReleaseGposeActorAsync(gone.Address), nameof(CommonSyncDomains.ReleaseGposeActorAsync));
                _charaDataManager.RevertChara(gone.HandledChara);
                _worldSync.DespawnWisp(gone);
            }
        }

        foreach (var user in members)
        {
            if (string.Equals(user.UID, _apiController.UID, StringComparison.Ordinal)) continue;
            _usersInLobby.TryAdd(user.UID, new GposeLobbyUserData(user));
        }
    }

    private async Task<CharaDataDownloadDto?> BuildOwnCharaData(string lobbyId)
    {
        var playerData = await _charaDataFileHandler.CreatePlayerData().ConfigureAwait(false);
        if (playerData == null) return null;

        if (!string.Equals(playerData.DataHash.Value, _lastCreatedCharaData?.ApiData.DataHash.Value, StringComparison.Ordinal)
            || !string.Equals(_lastCreatedCharaData?.Dto.Id, $"GPOSELOBBY:{lobbyId}", StringComparison.Ordinal))
        {
            var fileGamePaths = ProjectGamePaths(playerData, swaps: false);
            var fileSwapPaths = ProjectGamePaths(playerData, swaps: true);

            var (result, success) = await _charaDataManager.UploadFiles(fileGamePaths).ConfigureAwait(false);
            if (!success)
            {
                Logger.LogWarning("GPose appearance upload failed, not announcing: {result}", result);
                return null;
            }

            var dto = new CharaDataDownloadDto($"GPOSELOBBY:{lobbyId}", new UserData(_apiController.UID))
            {
                UpdatedDate = DateTime.UtcNow,
                ManipulationData = playerData.ManipulationData,
                CustomizeData = playerData.CustomizePlusData.GetValueOrDefault(Snowcloak.API.Data.Enum.ObjectKind.Player, string.Empty),
                FileGamePaths = fileGamePaths,
                FileSwaps = fileSwapPaths,
                GlamourerData = Snowcloak.Core.CharaData.SavedAppearance.Write(playerData) ?? string.Empty,
            };

            _lastCreatedCharaData = (playerData, dto);
        }

        return _lastCreatedCharaData?.Dto;
    }

    private static List<GamePathEntry> ProjectGamePaths(CharacterData playerData, bool swaps)
    {
        var replacements = playerData.FileReplacements[Snowcloak.API.Data.Enum.ObjectKind.Player];
        if (swaps)
        {
            return [.. replacements.Where(u => !string.IsNullOrEmpty(u.FileSwapPath))
                .SelectMany(u => u.GamePaths, (file, path) => new GamePathEntry(file.FileSwapPath, path))];
        }

        return [.. replacements.Where(u => string.IsNullOrEmpty(u.FileSwapPath))
            .SelectMany(u => u.GamePaths, (file, path) => new GamePathEntry(file.Hash, path))];
    }

    private void OnReceiveCharaData(CharaDataDownloadDto charaDataDownloadDto)
    {
        if (!TryGetUser(charaDataDownloadDto.Uploader, out var member))
            return;

        member.CharaData = charaDataDownloadDto;
        if (IsInLobby && member.Address != nint.Zero && !string.IsNullOrEmpty(member.AssociatedCharaName)
            && member.LastUpdatedCharaData > member.LastAppliedCharaDataDate)
            _ = ApplyCharaData(member);
    }

    private void OnUserJoinLobby(UserData userData)
    {
        lock (_lobbyStateGate)
        {
            _membershipRevision++;
            if (string.IsNullOrEmpty(CurrentGPoseLobbyId) || string.Equals(userData.UID, _apiController.UID, StringComparison.Ordinal))
                return;
            _usersInLobby.TryAdd(userData.UID, new GposeLobbyUserData(userData));
            if (!IsInLobby) return;
        }
        _ = _backgroundTasks.Run(() => PushOwnDataToJoiner(userData.UID), nameof(PushOwnDataToJoiner));
    }

    private void OnUserLeaveLobby(UserData userData)
    {
        lock (_lobbyStateGate)
        {
            _membershipRevision++;
            if (!IsInLobby) return;
            if (_usersInLobby.TryRemove(userData.UID, out var existing))
            {
                _ = _backgroundTasks.Run(() => _domains.ReleaseGposeActorAsync(existing.Address), nameof(CommonSyncDomains.ReleaseGposeActorAsync));
                _worldSync.DespawnWisp(existing);
            }
        }
    }

    private async Task PushOwnDataToJoiner(string targetUid)
    {
        if (!IsInLobby || !_usersInLobby.TryGetValue(targetUid, out var member)) return;
        var lobbyId = CurrentGPoseLobbyId!;
        var token = _lobbyToken;
        var dto = await BuildOwnCharaData(lobbyId).ConfigureAwait(false);
        if (dto == null || token.IsCancellationRequested || !IsInLobby
            || !string.Equals(lobbyId, CurrentGPoseLobbyId, StringComparison.Ordinal)
            || !_usersInLobby.TryGetValue(targetUid, out var current) || !ReferenceEquals(member, current)) return;

        ForceResendOwnData();
        await _apiController.GposeLobbyPushCharacterDataTo(targetUid, dto).ConfigureAwait(false);
    }

    private void ForceResendOwnData()
    {
        _poseSync.ForceResend();
        _worldSync.ForceResend();
    }

    private void RefreshGposeProvider()
    {
        if (!IsInLobby) return;
        ForceResendOwnData();
        foreach (var member in Members)
            member.RequestReapply();
    }

    private void OnEnterGpose()
    {
        _lastCreatedCharaData = null;
        ForceResendOwnData();
        _worldSync.DespawnAllWisps();
        foreach (var member in Members)
            member.Reset();
    }

    private void OnExitGpose()
    {
        _ = _backgroundTasks.Run(() => _domains.ReleaseGposeAsync(), nameof(CommonSyncDomains.ReleaseGposeAsync));
        _lastCreatedCharaData = null;
        ForceResendOwnData();
        foreach (var member in Members)
            member.Reset();
    }

    private void OnFrameworkUpdate()
    {
        _worldSync.UpdateWisps(DateTime.UtcNow);
    }

    private void OnCutsceneFrameworkUpdate()
    {
        if (!_dalamudUtil.IsInGpose || _lobbyToken.IsCancellationRequested || _backgroundTasks.IsStopping)
            return;

        var canSyncPose = PoseSyncAvailable;
        var canSyncWorld = _domains.OptionalAvailable(Snowcloak.API.CommonSync.SyncDomain.GposeWorld);
        foreach (var member in Members)
        {
            if (!string.IsNullOrWhiteSpace(member.AssociatedCharaName))
                member.Address = _dalamudUtil.GetGposeCharacterFromObjectTableByName(member.AssociatedCharaName, true)?.Address ?? nint.Zero;

            var address = member.Address;
            if (address == nint.Zero || member.IsApplyingCharacterData)
                continue;

            var token = _lobbyToken;
            if (canSyncPose && member.PoseUpdate.TryBegin(out var pose))
                _ = _backgroundTasks.Run(() => ApplyUpdate(member, address, member.PoseUpdate, pose,
                    (target, data) => _poseSync.ApplyPose(target, data, token), token), "GPose pose update");
            if (canSyncWorld && member.WorldUpdate.TryBegin(out var world))
                _ = _backgroundTasks.Run(() => ApplyUpdate(member, address, member.WorldUpdate, world, _worldSync.ApplyWorld, token), "GPose world update");
        }
    }

    private async Task ApplyUpdate<T>(GposeLobbyUserData member, nint address, GposePendingUpdate<T> pending,
        (T Value, long Revision) update, Func<nint, T, Task<bool>> apply, CancellationToken token) where T : struct
    {
        var applied = false;
        try
        {
            if (CanApplyUpdate(member, address, token))
                applied = await apply(address, update.Value).ConfigureAwait(false);
        }
        finally
        {
            pending.Complete(update.Revision, applied && CanApplyUpdate(member, address, token));
        }
    }

    private bool CanApplyUpdate(GposeLobbyUserData member, nint address, CancellationToken token)
    {
        return !token.IsCancellationRequested && _dalamudUtil.IsInGpose && !member.IsApplyingCharacterData
            && member.Address == address && _usersInLobby.TryGetValue(member.UserData.UID, out var current) && ReferenceEquals(current, member);
    }

    private void BeginLobby()
    {
        EndLobby();
        _lobbyCts = new CancellationTokenSource();
        _lobbyToken = _lobbyCts.Token;
    }

    private void EndLobby()
    {
        if (_lobbyCts != null)
        {
            _lobbyCts.Cancel();
            _lobbyCts.Dispose();
            _lobbyCts = null;
        }

        _lobbyToken = new CancellationToken(canceled: true);
    }

    private void ClearLobbyState(bool revertCharas)
    {
        CurrentGPoseLobbyId = string.Empty;
        _lastCreatedCharaData = null;
        _worldSync.ResetOwn();
        foreach (var member in _usersInLobby.Values)
        {
            if (revertCharas)
                _charaDataManager.RevertChara(member.HandledChara);
            _worldSync.DespawnWisp(member);
        }

        _usersInLobby.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _tick.Dispose();
        _cutsceneTick.Dispose();
        base.Dispose(disposing);
        if (disposing)
        {
            EndLobby();
            ClearLobbyState(revertCharas: true);
            _backgroundTasks.StopAccepting();
            _backgroundTasks.StopSynchronously(Logger, TimeSpan.FromSeconds(2), nameof(GposeLobbySession));
            _poseSync.Dispose();
            _worldSync.Dispose();
            DisposeOwnedResources();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _tick.Dispose();
        _cutsceneTick.Dispose();
        base.Dispose(disposing: true);
        EndLobby();
        ClearLobbyState(revertCharas: true);
        await _backgroundTasks.StopAsync().ConfigureAwait(false);
        _poseSync.Dispose();
        _worldSync.Dispose();
        DisposeOwnedResources();
        GC.SuppressFinalize(this);
    }

    private void DisposeOwnedResources()
    {
        _charaDataCreationSemaphore.Dispose();
        _charaDataSpawnSemaphore.Dispose();
    }
}
