using Dalamud.Game.ClientState.Objects.SubKinds;
using ElezenTools.Services;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Data;
using Snowcloak.API.Dto.CharaData;
using Snowcloak.Core.CharaData;
using Snowcloak.Interop.Ipc;
using Snowcloak.Services.CharaData.Models;
using Snowcloak.Utils;
using Snowcloak.WebAPI;
using System.Diagnostics;

namespace Snowcloak.Services.CharaData;

internal sealed class GposePoseSync : IDisposable
{
    private readonly ILogger _logger;
    private readonly GposeLobbySession _session;
    private readonly CommonSyncDomains _domains;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ApiController _apiController;
    private readonly BackgroundTaskTracker _backgroundTasks;
    private readonly CancellationTokenSource _loopCts = new();
    private int _forceResendVersion;
    private int _disposed;

    public GposePoseSync(ILogger logger, GposeLobbySession session, CommonSyncDomains domains,
        DalamudUtilService dalamudUtil, ApiController apiController)
    {
        _logger = logger;
        _session = session;
        _domains = domains;
        _dalamudUtil = dalamudUtil;
        _apiController = apiController;
        _backgroundTasks = new BackgroundTaskTracker(logger);
        _ = _backgroundTasks.Run(() => CaptureLoop(_loopCts.Token), nameof(GposePoseSync));
    }

    public void ForceResend() => Interlocked.Increment(ref _forceResendVersion);

    public void OnReceivePose(UserData userData, PoseData poseData)
    {
        if (_session.TryGetUser(userData, out var member))
            member.FullPoseData = poseData;
    }

    public Task<bool> ApplyPose(nint address, PoseData poseData, CancellationToken token)
    {
        return _domains.SetGposeTogetherPoseAsync(address, PoseDataCodec.ToBrioJson(poseData), token);
    }

    private async Task CaptureLoop(CancellationToken ct)
    {
        var sinceChange = Stopwatch.StartNew();
        PoseData? lastSentPose = null;
        var sentForceVersion = 0;

        while (!ct.IsCancellationRequested)
        {
            var delay = sinceChange.Elapsed < GposeCadence.PoseActiveWindow ? GposeCadence.PoseActiveTick : GposeCadence.PoseIdleTick;
            await Task.Delay(delay, ct).ConfigureAwait(false);

            if (!_dalamudUtil.IsInGpose) continue;
            if (!_session.IsInLobby || !_session.HasMembers) continue;
            if (!_domains.GposeTogetherAvailable) continue;

            try
            {
                IPlayerCharacter? chara = await _dalamudUtil.GetPlayerCharacterAsync().ConfigureAwait(false);
                if (chara == null) continue;

                var gposeChara = (IPlayerCharacter?)await _dalamudUtil
                    .GetGposeCharacterFromObjectTableByNameAsync(chara.Name.TextValue, true).ConfigureAwait(false);
                if (gposeChara == null || gposeChara.Address == nint.Zero) continue;

                var document = await _domains.CaptureGposeTogetherPose(gposeChara.Address).ConfigureAwait(false);
                if (document == null) continue;
                var poseData = new PoseData { CommonSyncDocument = document };

                var changed = lastSentPose == null || !PoseEquals(poseData, lastSentPose.Value);
                if (changed)
                    sinceChange.Restart();

                var forceVersion = Volatile.Read(ref _forceResendVersion);
                if (!changed && forceVersion == sentForceVersion)
                    continue;

                if (await _apiController.GposeLobbyPushPoseData(poseData).ConfigureAwait(false))
                {
                    lastSentPose = poseData;
                    sentForceVersion = forceVersion;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error during GPose pose capture");
            }
        }
    }

    private static bool PoseEquals(PoseData a, PoseData b)
    {
        return (a.CommonSyncDocument ?? []).AsSpan().SequenceEqual(b.CommonSyncDocument ?? []);
    }

    private static bool BonesEqual(Dictionary<string, BoneData>? x, Dictionary<string, BoneData>? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is null || y is null) return false;
        if (x.Count != y.Count) return false;

        foreach (var (key, value) in x)
        {
            if (!y.TryGetValue(key, out var other) || !other.Equals(value))
                return false;
        }

        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _loopCts.Cancel();
        _backgroundTasks.StopAccepting();
        _backgroundTasks.StopSynchronously(_logger, TimeSpan.FromSeconds(2), nameof(GposePoseSync));
        _loopCts.Dispose();
    }
}
