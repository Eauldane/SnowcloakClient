using Snowcloak.API.Dto.User;
using Snowcloak.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace Snowcloak.WebAPI;

public partial class ApiController
{
    private async Task ReconcileConnectionState()
    {
        var (_, token) = CapturePairConnection();
        await _pairCallbackGate.WaitAsync(token).ConfigureAwait(false);
        var timer = Stopwatch.StartNew();
        long listMilliseconds, memberMilliseconds, pairMilliseconds, snapshotThrough;
        List<(long Sequence, Func<Task> Apply)> pending = [];
        try
        {
            lock (_connectionStateLock)
            {
                token.ThrowIfCancellationRequested();
                _chatPairStateReady = false;
                _pairManager.SuspendSynchronisation();
                snapshotThrough = _sessionResumeState.CaptureSnapshotBoundary();
                _pendingPairEvents = pending;
            }

            try
            {
                var onlineTask = UserGetOnlinePairs();
                var userPairsTask = UserGetPairedClients();
                var groupsTask = GroupsGetAll();
                await Task.WhenAll(onlineTask, userPairsTask, groupsTask).WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var groups = await groupsTask.ConfigureAwait(false);
                listMilliseconds = timer.ElapsedMilliseconds;
                timer.Restart();
                var groupUsers = await Task.WhenAll(groups.Select(GroupsGetUsersInGroup)).WaitAsync(token).ConfigureAwait(false);
                memberMilliseconds = timer.ElapsedMilliseconds;
                timer.Restart();
                lock (_connectionStateLock)
                {
                    token.ThrowIfCancellationRequested();
                    _pairManager.ReconcileServerState(userPairsTask.Result, groups,
                        groupUsers.SelectMany(users => users).ToList(), onlineTask.Result);
                    _sessionResumeState.CommitFullResync(snapshotThrough);
                }
            }
            finally
            {
                lock (_connectionStateLock) _pendingPairEvents = null;
                await ApplyPendingPairEventsAsync(pending, token).ConfigureAwait(false);
            }

            pairMilliseconds = timer.ElapsedMilliseconds;
            timer.Restart();
            lock (_connectionStateLock)
            {
                token.ThrowIfCancellationRequested();
                _chatPairStateReady = true;
                _pairManager.ResumeSynchronisation();
            }
        }
        finally { _pairCallbackGate.Release(); }

        Mediator.Publish(new ChatPairStateReadyMessage());
        Logger.LogInformation("Chat bootstrap ready: lists={ListMs}ms, group members={MemberMs}ms, local pairs={PairMs}ms, queued events={EventCount}, ready dispatch={DispatchMs}ms",
            listMilliseconds, memberMilliseconds, pairMilliseconds, pending.Count, timer.ElapsedMilliseconds);

        var visible = _pairManager.GetVisibleUsers()
            .Select(user => new OnlineUserIdentDto(user, string.Empty))
            .ToList();
        _ = _backgroundTasks.Run(() => ResolveManifestsForVisiblePairs(visible), nameof(ResolveManifestsForVisiblePairs));
    }

    private static async Task ApplyPendingPairEventsAsync(List<(long Sequence, Func<Task> Apply)> pending, CancellationToken token)
    {
        if (pending.All(e => e.Sequence > 0)) pending.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));
        List<Exception>? failures = null;
        foreach (var entry in pending)
        {
            token.ThrowIfCancellationRequested();
            try { await entry.Apply().ConfigureAwait(false); }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                (failures ??= []).Add(ex);
            }
        }
        if (failures != null) throw new AggregateException("Could not apply all pair changes during reconnect.", failures);
    }
}
