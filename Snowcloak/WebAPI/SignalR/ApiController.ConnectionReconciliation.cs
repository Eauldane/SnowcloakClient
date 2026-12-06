using Snowcloak.API.Dto.User;
using Snowcloak.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace Snowcloak.WebAPI;

public partial class ApiController
{
    private async Task ReconcileConnectionState()
    {
        _chatPairStateReady = false;
        _pairManager.SuspendSynchronisation();
        var timer = Stopwatch.StartNew();
        long listMilliseconds;
        long memberMilliseconds = 0;
        var generation = _inboundDispatcher.Generation;
        await _pairCallbackGate.WaitAsync().ConfigureAwait(false);
        try
        {
            while (true)
            {
                var revision = Volatile.Read(ref _pairEventRevision);
                var onlineTask = UserGetOnlinePairs();
                var userPairsTask = UserGetPairedClients();
                var groupsTask = GroupsGetAll();
                await Task.WhenAll(onlineTask, userPairsTask, groupsTask).ConfigureAwait(false);
                var groups = await groupsTask.ConfigureAwait(false);
                listMilliseconds = timer.ElapsedMilliseconds;
                timer.Restart();
                var groupUsers = await Task.WhenAll(groups.Select(GroupsGetUsersInGroup)).ConfigureAwait(false);
                memberMilliseconds = timer.ElapsedMilliseconds;
                lock (_connectionStateLock)
                {
                    if (generation != _inboundDispatcher.Generation)
                        throw new OperationCanceledException("Connection changed during pair reconciliation.");
                    if (revision != Volatile.Read(ref _pairEventRevision)) continue;
                    _pairManager.ReconcileServerState(userPairsTask.Result, groups,
                        groupUsers.SelectMany(users => users).ToList(), onlineTask.Result);
                    _snapshotEventRevision = revision;
                    _sessionResumeState.CommitFullResync();
                }
                timer.Restart();
                break;
            }
        }
        finally { _pairCallbackGate.Release(); }

        var pairMilliseconds = timer.ElapsedMilliseconds;
        timer.Restart();
        lock (_connectionStateLock)
        {
            if (generation != _inboundDispatcher.Generation)
                throw new OperationCanceledException("Connection changed during pair reconciliation.");
            _chatPairStateReady = true;
            _pairManager.ResumeSynchronisation();
        }
        Mediator.Publish(new ChatPairStateReadyMessage());
        Logger.LogInformation("Chat bootstrap ready: lists={ListMs}ms, group members={MemberMs}ms, local pairs={PairMs}ms, ready dispatch={DispatchMs}ms",
            listMilliseconds, memberMilliseconds, pairMilliseconds, timer.ElapsedMilliseconds);
        _sessionGraceFlight.Cancel();
        
        var visible = _pairManager.GetVisibleUsers()
            .Select(user => new OnlineUserIdentDto(user, string.Empty))
            .ToList();
        _ = _backgroundTasks.Run(() => ResolveManifestsForVisiblePairs(visible), nameof(ResolveManifestsForVisiblePairs));
    }
}
