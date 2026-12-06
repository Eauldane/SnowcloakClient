using MessagePack;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Dto;
using Snowcloak.API.Dto.Group;
using Snowcloak.API.Dto.Manifest;
using Snowcloak.API.Dto.Session;
using Snowcloak.API.Dto.User;
using Snowcloak.API.Protocol;
using Snowcloak.API.Dto.Chat;
using Snowcloak.WebAPI.SignalR;
using ConnectionServerState = Snowcloak.WebAPI.SignalR.Utils.ServerState;

namespace Snowcloak.WebAPI;

public partial class ApiController
{
    public async Task<SessionResumeResponseDto> SessionResume(SessionResumeRequestDto dto)
    {
        var hub = _snowHub;
        if (hub == null)
        {
            return new SessionResumeResponseDto { Result = SessionResumeResult.ResyncRequired };
        }

        return await hub.InvokeAsync<SessionResumeResponseDto>(nameof(SessionResume), dto).ConfigureAwait(false);
    }

    public async Task SessionEnd()
    {
        var hub = _snowHub;
        if (hub == null || hub.State != HubConnectionState.Connected)
        {
            return;
        }

        await hub.InvokeAsync(nameof(SessionEnd)).ConfigureAwait(false);
    }

    private CancellationTokenSource _pairConnectionCts = new();
    private readonly Lock _connectionStateLock = new();
    private readonly SemaphoreSlim _pairCallbackGate = new(1, 1);
    private long _pairEventRevision;
    private long _snapshotEventRevision;

    private void ExpirePairConnection()
    {
        lock (_connectionStateLock)
        {
            _chatPairStateReady = false;
            _pairConnectionCts.Cancel();
            _pairConnectionCts.Dispose();
            _pairConnectionCts = new();
            _manifestResolutionsInFlight.Clear();
            _inboundDispatcher.ExpireConnection();
            _pairManager.SuspendSynchronisation();
        }
    }

    private (long Generation, CancellationToken Token) CapturePairConnection()
    {
        lock (_connectionStateLock) return (_inboundDispatcher.Generation, _pairConnectionCts.Token);
    }

    internal bool IsCurrentCallbackTransport(HubConnection hub) => ReferenceEquals(_snowHub, hub);

    internal Task RouteSessionEvent<T>(T payload, Func<T, Task> handler)
        where T : ISequencedSessionEvent
    {
        if (payload is RoomMemberJoinedDto or RoomMemberLeftDto)
            return _sessionResumeState.RouteAsync(payload, () => handler(payload), coveredByPairSnapshot: false);
        var revision = Interlocked.Increment(ref _pairEventRevision);
        var generation = _inboundDispatcher.Generation;
        return _sessionResumeState.RouteAsync(payload, async () =>
        {
            await _pairCallbackGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (generation != _inboundDispatcher.Generation || revision <= _snapshotEventRevision) return;
                if (payload is ManifestNotificationDto manifest && revision != Volatile.Read(ref _pairEventRevision))
                {
                    if (_chatPairStateReady)
                        _ = _backgroundTasks.Run(() => RequestPairManifest(manifest.User), nameof(RequestPairManifest));
                    return;
                }
                await handler(payload).ConfigureAwait(false);
            }
            finally { _pairCallbackGate.Release(); }
        });
    }

    private async Task<bool> TryResumeSessionAsync(ConnectionDto connection)
    {
        if (string.IsNullOrEmpty(connection.SessionId)
            || !string.Equals(_sessionResumeState.SessionId, connection.SessionId, StringComparison.Ordinal))
        {
            _sessionResumeState.AbandonBuffer();
            _sessionResumeState.Establish(connection.SessionId);
            var boundary = await SessionResume(new SessionResumeRequestDto { SessionId = connection.SessionId }).ConfigureAwait(false);
            _sessionResumeState.BeginFullResync(connection.SessionId, boundary.ReplayThrough);
            return false;
        }

        Logger.LogDebug("Resuming session");
        ServerState = ConnectionServerState.Resuming;
        var response = await SessionResume(_sessionResumeState.CreateRequest()).ConfigureAwait(false);
        if (response.Result != SessionResumeResult.Resumed)
        {
            ServerState = ConnectionServerState.Connected;
            _sessionResumeState.BeginFullResync(connection.SessionId, response.ReplayThrough);
            return false;
        }

        try
        {
            await _sessionResumeState.CompleteAsync(response, ApplyReplayEventAsync).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Session replay failed; requesting full re-sync");
            _sessionResumeState.BeginFullResync(connection.SessionId, response.ReplayThrough);
            ServerState = ConnectionServerState.Connected;
            return false;
        }
        Logger.LogDebug("Session replay completed");
        ServerState = ConnectionServerState.Connected;
        return true;
    }

    private Task ApplyReplayEventAsync(SessionReplayEventDto entry)
    {
        return entry.Kind switch
        {
            SessionEventKind.UserSendOnline => Client_UserSendOnline(Deserialize<OnlineUserIdentDto>(entry)),
            SessionEventKind.UserSendOffline => Client_UserSendOffline(Deserialize<UserDto>(entry)),
            SessionEventKind.UserAddClientPair => Client_UserAddClientPair(Deserialize<UserPairDto>(entry)),
            SessionEventKind.UserRemoveClientPair => Client_UserRemoveClientPair(Deserialize<UserDto>(entry)),
            SessionEventKind.UserUpdateSelfPairPermissions => Client_UserUpdateSelfPairPermissions(Deserialize<UserPermissionsDto>(entry)),
            SessionEventKind.UserUpdateOtherPairPermissions => Client_UserUpdateOtherPairPermissions(Deserialize<UserPermissionsDto>(entry)),
            SessionEventKind.UserReceiveManifest => Task.CompletedTask,
            SessionEventKind.UserUpdateProfile => Client_UserUpdateProfile(Deserialize<UserDto>(entry)),
            SessionEventKind.CharacterProfileChanged => Client_CharacterProfileChanged(Deserialize<CharacterProfileChangedDto>(entry)),
            SessionEventKind.GroupSendInfo => Client_GroupSendInfo(Deserialize<GroupInfoDto>(entry)),
            SessionEventKind.GroupSendFullInfo => Client_GroupSendFullInfo(Deserialize<GroupFullInfoDto>(entry)),
            SessionEventKind.GroupDelete => Client_GroupDelete(Deserialize<GroupDto>(entry)),
            SessionEventKind.GroupPairJoined => Client_GroupPairJoined(Deserialize<GroupPairFullInfoDto>(entry)),
            SessionEventKind.GroupPairLeft => Client_GroupPairLeft(Deserialize<GroupPairDto>(entry)),
            SessionEventKind.GroupChangePermissions => Client_GroupChangePermissions(Deserialize<GroupPermissionDto>(entry)),
            SessionEventKind.GroupPairChangePermissions => Client_GroupPairChangePermissions(Deserialize<GroupPairUserPermissionDto>(entry)),
            SessionEventKind.GroupPairChangeLabels => Client_GroupPairChangeLabels(Deserialize<GroupMemberLabelsDto>(entry)),
            SessionEventKind.GroupPairChangeUserInfo => Client_GroupPairChangeUserInfo(Deserialize<GroupPairUserInfoDto>(entry)),
            SessionEventKind.UserReceiveApplicationReceipt => Client_UserReceiveApplicationReceipt(Deserialize<PairApplicationReceiptDto>(entry)),
            SessionEventKind.RoomMemberJoined => Client_RoomMemberJoined(Deserialize<RoomMemberJoinedDto>(entry)),
            SessionEventKind.RoomMemberLeft => Client_RoomMemberLeft(Deserialize<RoomMemberLeftDto>(entry)),
            _ => Task.CompletedTask,
        };
    }

    private static T Deserialize<T>(SessionReplayEventDto entry)
    {
        return MessagePackSerializer.Deserialize<T>(entry.Payload);
    }
}
