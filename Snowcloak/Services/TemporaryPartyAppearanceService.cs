using Dalamud.Plugin.Services;
using ElezenTools.Core.Async;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Dto.TemporaryAppearance;
using Snowcloak.API.Protocol;
using Snowcloak.Configuration;
using Snowcloak.Core.Scheduling;
using Snowcloak.Game.Scheduling;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services.Mediator;
using Snowcloak.Utils;
using Snowcloak.WebAPI;

namespace Snowcloak.Services;

public sealed class TemporaryPartyAppearanceService : MediatorSubscriberBase, IHostedService
{
    private static readonly TimeSpan MinimumRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HubFailureRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(5);

    private const string TemporarySyncEnabledMessage =
        "[Snowcloak] Temporary party syncing is currently enabled, and you are sharing your appearance with party members who also have it enabled.";

    private readonly ITemporaryRosterReader _rosterReader;
    private readonly ApiController _api;
    private readonly PairManager _pairs;
    private readonly IChatGui _chatGui;
    private readonly SnowcloakConfigService _config;
    private readonly GameStateTracker _gameState;
    private readonly IFrameTickHandle _tick;
    private readonly BackgroundTaskTracker _backgroundTasks;
    private readonly SemaphoreSlim _networkGate = new(1, 1);
    private readonly object _leaseLock = new();
    private readonly Dictionary<(string Uid, TemporaryAppearanceSourceKind Source), long> _leaseDeadlines = [];
    private readonly Dictionary<TemporaryAppearanceSourceKind, SourceState> _sources = new()
    {
        [TemporaryAppearanceSourceKind.Party] = new(),
        [TemporaryAppearanceSourceKind.Alliance] = new(),
    };
    private TemporaryAppearanceDescriptor? _descriptor;
    private long _renewDescriptorAtUnixMs;
    private int _networkInFlight;
    private int _snapshotRefreshPending;
    private volatile TemporaryPairDto[] _temporaryPairs = [];
    private long _nextPairRefresh;
    public IReadOnlyList<TemporaryPairDto> TemporaryPairs => _temporaryPairs;
    private ulong _viewRevision;
    private ulong _peerConsentSequence;

    public TemporaryPartyAppearanceService(ILogger<TemporaryPartyAppearanceService> logger,
        ITemporaryRosterReader rosterReader, ApiController api, PairManager pairs,
        IChatGui chatGui, SnowcloakConfigService config, GameStateTracker gameState,
        SnowMediator mediator, IFrameScheduler scheduler)
        : base(logger, mediator)
    {
        _rosterReader = rosterReader;
        _api = api;
        _pairs = pairs;
        _chatGui = chatGui;
        _config = config;
        _gameState = gameState;
        _backgroundTasks = new BackgroundTaskTracker(logger);
        _tick = scheduler.Register("TemporaryPartyAppearance", TickInterval.EveryMilliseconds(500),
            TickPriority.Normal, OnFrameworkTick, FrameGates.Dead, FrameGates.Zoning, FrameGates.Cutscene);

        Mediator.Subscribe<ConnectedMessage>(this, message => ResetForConnection(message.Connection.TemporaryAppearance));
        Mediator.Subscribe<DisconnectedMessage>(this, _ => ClearLocalState());
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => SuspendAllSources(TemporaryAppearanceOperation.Reset, "ZoneTemporaryAppearance"));
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => SuspendAllSources(TemporaryAppearanceOperation.Reset, "LogoutTemporaryAppearance"));
        Mediator.Subscribe<TemporaryAppearanceInvalidatedMessage>(this, _ => RequestSnapshot());
    }

    private void RequestSnapshot()
    {
        Interlocked.Exchange(ref _snapshotRefreshPending, 1);
        TryQueueSnapshotRefresh();
    }

    public int ActivePeerCount => _pairs.GetTemporaryAppearancePairs().Count(pair =>
        pair.TemporaryAppearance!.Grants.Any(grant => grant.Source != TemporaryAppearanceSourceKind.Frostbrand));
    public bool IsSupported => _api.SupportsTemporaryAppearance;
    public bool IsAutomaticallySuspended => _gameState.IsInInstancedDutyOrPvP;

    public int GetRemainingLeaseMs(string uid, TemporaryAppearanceSourceKind source)
    {
        lock (_leaseLock)
        {
            return _leaseDeadlines.TryGetValue((uid, source), out var deadline)
                ? (int)Math.Clamp(deadline - Environment.TickCount64, 0, int.MaxValue)
                : 0;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _tick.Dispose();
        Mediator.UnsubscribeAll(this);
        await StopAllAsync().ConfigureAwait(false);
        await _backgroundTasks.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAllAsync()
    {
        SuspendLocalSources();
        var descriptor = _descriptor;
        if (descriptor == null || !_api.IsConnected)
        {
            ClearLocalState();
            return;
        }
        await _networkGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var source in descriptor.Sources.Where(source => _sources.ContainsKey(source.Kind)))
                await SendOperationAsync(descriptor, source.Kind, TemporaryAppearanceOperation.Disable, null,
                    bypassRetry: true).ConfigureAwait(false);
        }
        finally
        {
            _networkGate.Release();
        }
    }

    public async Task StopPeerAsync(string uid)
    {
        var descriptor = _descriptor;
        if (descriptor == null || !_api.IsConnected || string.IsNullOrWhiteSpace(uid))
            return;
        await _networkGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var snapshot = await _api.TemporaryAppearanceSetPeerConsent(new TemporaryAppearancePeerConsentCommand
            {
                ServerEpoch = descriptor.ServerEpoch,
                BindingId = descriptor.BindingId,
                PeerUid = uid,
                PeerCommandSequence = ++_peerConsentSequence,
                AllowTemporarySync = false,
            }).ConfigureAwait(false);
            ApplySnapshot(snapshot);
        }
        finally
        {
            _networkGate.Release();
        }
    }

    public async Task StopPairAsync(Guid pairId)
    {
        var descriptor = _descriptor;
        await _networkGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (descriptor == null || !ReferenceEquals(descriptor, _descriptor) || !_api.IsConnected)
                throw new InvalidOperationException("Reconnect to manage pairs.");
            ApplySnapshot(await _api.UserStopTemporaryPair(pairId).ConfigureAwait(false));
        }
        finally
        {
            _networkGate.Release();
        }
    }

    private void ResetForConnection(TemporaryAppearanceDescriptor? descriptor)
    {
        _descriptor = descriptor;
        _temporaryPairs = [];
        lock (_leaseLock) _leaseDeadlines.Clear();
        Interlocked.Exchange(ref _renewDescriptorAtUnixMs, NextDescriptorRenewal());
        _viewRevision = 0;
        _peerConsentSequence = 0;
        Interlocked.Exchange(ref _snapshotRefreshPending, 0);
        foreach (var state in _sources.Values) state.Reset();
        _pairs.ReconcileTemporaryAppearance(new TemporaryAppearanceSnapshot());
        if (descriptor != null && _config.Current.PairingSystemEnabled) RequestSnapshot();
    }

    private void ClearLocalState()
    {
        _descriptor = null;
        _temporaryPairs = [];
        Interlocked.Exchange(ref _snapshotRefreshPending, 0);
        foreach (var state in _sources.Values) state.Reset();
        lock (_leaseLock) _leaseDeadlines.Clear();
        _pairs.ReconcileTemporaryAppearance(new TemporaryAppearanceSnapshot());
    }

    private void OnFrameworkTick()
    {
        try
        {
            var descriptor = _descriptor;
            var automaticallySuspended = IsAutomaticallySuspended;
            if (descriptor != null)
            {
                ExpireLocalLeases();
                if (_temporaryPairs.Length > 0 && Environment.TickCount64 >= Interlocked.Read(ref _nextPairRefresh)
                    && QueueNetworkOperation(RefreshSnapshotAsync, nameof(RefreshSnapshotAsync)))
                    Interlocked.Exchange(ref _nextPairRefresh, Environment.TickCount64 + 15_000);
            }
            var renewalDue = descriptor != null && _api.SupportsTemporaryAppearance
                && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= Volatile.Read(ref _renewDescriptorAtUnixMs);
            if (!_config.Current.EnableTemporaryPartyAllianceAppearance || descriptor == null
                || !_api.SupportsTemporaryAppearance || automaticallySuspended)
            {
                if (_sources.Values.Any(state => state.ClaimEnabled))
                {
                    var operationName = automaticallySuspended
                        ? "SuspendTemporaryAppearanceForDuty"
                        : "DisableTemporaryAppearance";
                    SuspendAllSources(TemporaryAppearanceOperation.Disable, operationName);
                }
                if (renewalDue) QueueNetworkOperation(RenewDescriptorAsync, nameof(RenewDescriptorAsync));
                return;
            }
            if (renewalDue)
            {
                QueueNetworkOperation(RenewDescriptorAsync, nameof(RenewDescriptorAsync));
                return;
            }
            if (!_rosterReader.TryCapture(out var capture))
            {
                SuspendAllSources(TemporaryAppearanceOperation.Reset, "ResetTemporaryAppearance");
                return;
            }

            var state = _sources[capture.Source];
            var rosterKey = $"{(byte)capture.Layout}:" + string.Join(',', capture.ContentIds);
            if (!string.Equals(state.CandidateRoster, rosterKey, StringComparison.Ordinal))
            {
                state.CandidateRoster = rosterKey;
                state.StableSamples = 1;
                return;
            }
            state.StableSamples++;
            if (state.StableSamples < 2) return;
            var now = DateTimeOffset.UtcNow;
            if ((!string.Equals(state.AcceptedRoster, rosterKey, StringComparison.Ordinal)
                 || now >= state.RefreshAtUtc)
                && CanPublishCapture(capture.Source, now))
                QueueNetworkOperation(() => PublishCaptureAsync(descriptor, capture), "PublishTemporaryAppearance");
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to capture the temporary party/alliance roster");
        }
    }

    private static long NextDescriptorRenewal()
    {
        var now = DateTimeOffset.UtcNow;
        var midnight = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        return (now.AddHours(1) < midnight ? now.AddHours(1) : midnight).ToUnixTimeMilliseconds();
    }

    private async Task RenewDescriptorAsync()
    {
        var previous = _descriptor;
        try
        {
            var renewed = await _api.TemporaryAppearanceRenew().ConfigureAwait(false);
            if (!ReferenceEquals(previous, _descriptor)) return;
            _descriptor = renewed;
            Interlocked.Exchange(ref _renewDescriptorAtUnixMs, NextDescriptorRenewal());
            if (previous != null && !previous.ServerEpoch.AsSpan().SequenceEqual(renewed.ServerEpoch))
                foreach (var state in _sources.Values) { state.AcceptedRoster = string.Empty; state.RefreshAtUtc = DateTimeOffset.MinValue; }
        }
        catch
        {
            if (ReferenceEquals(previous, _descriptor)) Interlocked.Exchange(ref _renewDescriptorAtUnixMs, DateTimeOffset.UtcNow.Add(MinimumRetryDelay).ToUnixTimeMilliseconds());
            throw;
        }
    }

    private async Task PublishCaptureAsync(TemporaryAppearanceDescriptor descriptor, TemporaryRosterCapture capture)
    {
        foreach (var other in _sources.Where(entry => entry.Key != capture.Source && entry.Value.ClaimEnabled))
        {
            if (!await SendOperationAsync(descriptor, other.Key, TemporaryAppearanceOperation.Reset, null).ConfigureAwait(false))
                return;
        }
        await SendOperationAsync(descriptor, capture.Source, TemporaryAppearanceOperation.ReplaceComplete, capture)
            .ConfigureAwait(false);
    }

    private bool CanPublishCapture(TemporaryAppearanceSourceKind sourceKind, DateTimeOffset now)
        => _sources[sourceKind].CanAttempt(now)
           && _sources.Where(entry => entry.Key != sourceKind && entry.Value.ClaimEnabled)
               .All(entry => entry.Value.CanAttempt(now));

    private async Task<bool> SendOperationAsync(TemporaryAppearanceDescriptor descriptor,
        TemporaryAppearanceSourceKind sourceKind, TemporaryAppearanceOperation operation,
        TemporaryRosterCapture? capture, bool bypassRetry = false)
    {
        if (!_api.IsConnected) return false;
        var state = _sources[sourceKind];
        var source = descriptor.Sources.SingleOrDefault(item => item.Kind == sourceKind);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var epoch = source?.ClaimEpochs.SingleOrDefault(item => item.ValidFromUnixMs <= now && item.ValidUntilUnixMs > now);
        if (source == null || epoch == null)
        {
            state.ScheduleServerRetry(HubFailureRetryDelay);
            return false;
        }

        if (!bypassRetry && !state.CanAttempt(DateTimeOffset.UtcNow)) return false;
        List<CompleteRosterObservation> observations = [];
        var publishedRoster = string.Empty;
        if (operation == TemporaryAppearanceOperation.ReplaceComplete)
        {
            var value = capture ?? throw new InvalidOperationException("A replace command requires a roster capture.");
            if (value.ContentIds.Length > source.MaxMembers) return false;
            publishedRoster = $"{(byte)value.Layout}:" + string.Join(',', value.ContentIds);
            observations.Add(BuildObservation(value, epoch));
            if (!string.Equals(state.AcceptedRoster, state.CandidateRoster, StringComparison.Ordinal)) state.Generation++;
        }

        TemporaryAppearanceCommandResult result;
        try
        {
            result = await _api.TemporaryAppearanceUpdate(new TemporaryAppearanceSourceCommand
            {
                ServerEpoch = descriptor.ServerEpoch,
                BindingId = descriptor.BindingId,
                Source = sourceKind,
                SourceGeneration = state.Generation,
                CommandSequence = ++state.Sequence,
                Operation = operation,
                EpochObservations = observations,
                SendCategories = _config.Current.TemporaryPartySendCategories & source.AllowedCategories,
                ReceiveCategories = _config.Current.TemporaryPartyReceiveCategories & source.AllowedCategories,
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HubException)
        {
            state.ScheduleFailureRetry(HubFailureRetryDelay);
            throw;
        }
        catch (Exception)
        {
            state.ScheduleFailureRetry(MinimumRetryDelay);
            throw;
        }

        state.Sequence = Math.Max(state.Sequence, result.AcceptedCommandSequence);
        if (result.Status is TemporaryAppearanceCommandStatus.Applied or TemporaryAppearanceCommandStatus.Duplicate)
        {
            state.ResetRetry();
            state.ClaimEnabled = operation == TemporaryAppearanceOperation.ReplaceComplete;
            state.LocalRosterAvailable = state.ClaimEnabled;
            // The framework-thread candidate may have changed while this request was in flight.
            // Record only the roster actually acknowledged by the server so the next tick retries.
            state.AcceptedRoster = state.ClaimEnabled ? publishedRoster : string.Empty;
            if (state.ClaimEnabled)
                state.RefreshAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(Math.Max(1000, source.RefreshMs));
        }
        else if (result.Status == TemporaryAppearanceCommandStatus.Disabled)
        {
            state.ResetRetry();
            state.ClaimEnabled = false;
            state.LocalRosterAvailable = false;
            state.AcceptedRoster = string.Empty;
        }
        else if (result.Status == TemporaryAppearanceCommandStatus.RateLimited)
        {
            state.ScheduleServerRetry(result.RetryAfterMs > 0
                ? TimeSpan.FromMilliseconds(result.RetryAfterMs)
                : HubFailureRetryDelay);
        }
        else if (result.Status == TemporaryAppearanceCommandStatus.Stale)
        {
            state.ScheduleServerRetry(MinimumRetryDelay);
        }
        else
        {
            state.ScheduleServerRetry(HubFailureRetryDelay);
        }
        ApplySnapshot(result.Snapshot);
        return result.Status is TemporaryAppearanceCommandStatus.Applied
            or TemporaryAppearanceCommandStatus.Duplicate
            or TemporaryAppearanceCommandStatus.Disabled;
    }

    private async Task RefreshSnapshotAsync()
    {
        var descriptor = _descriptor;
        if (descriptor == null || !_api.SupportsTemporaryAppearance) return;
        var snapshot = await _api.TemporaryAppearanceGetSnapshot(new TemporaryAppearanceSnapshotRequest
        {
            ServerEpoch = descriptor.ServerEpoch,
            BindingId = descriptor.BindingId,
            KnownViewRevision = _viewRevision,
        }).ConfigureAwait(false);
        ApplySnapshot(snapshot);
    }

    private void ApplySnapshot(TemporaryAppearanceSnapshot snapshot)
    {
        var descriptor = _descriptor;
        if (descriptor == null || !snapshot.BindingId.AsSpan().SequenceEqual(descriptor.BindingId)
            || !snapshot.ServerEpoch.AsSpan().SequenceEqual(descriptor.ServerEpoch)
            || snapshot.ViewRevision < _viewRevision) return;
        _viewRevision = snapshot.ViewRevision;
        _temporaryPairs = [.. snapshot.TemporaryPairs];
        Interlocked.Exchange(ref _nextPairRefresh, Environment.TickCount64 + 15_000);
        HashSet<TemporaryAppearanceSourceKind> allowedSources =
            _config.Current.EnableTemporaryPartyAllianceAppearance && !IsAutomaticallySuspended
                ? _sources.Where(entry => entry.Value.LocalRosterAvailable).Select(entry => entry.Key).ToHashSet()
                : [];
        allowedSources.Add(TemporaryAppearanceSourceKind.Frostbrand);
        var localSnapshot = new TemporaryAppearanceSnapshot
        {
            ServerEpoch = snapshot.ServerEpoch,
            BindingId = snapshot.BindingId,
            ViewRevision = snapshot.ViewRevision,
            ServerNowUnixMs = snapshot.ServerNowUnixMs,
            OwnSources = snapshot.OwnSources,
            Peers = snapshot.Peers.Select(peer => new TemporaryAppearancePeer
            {
                User = peer.User,
                CharacterIdent = peer.CharacterIdent,
                Grants = peer.Grants.Where(grant => allowedSources.Contains(grant.Source)).ToList(),
            }).Where(peer => peer.Grants.Count > 0).ToList(),
        };
        var now = Environment.TickCount64;
        lock (_leaseLock)
        {
            _leaseDeadlines.Clear();
            foreach (var peer in localSnapshot.Peers)
            foreach (var grant in peer.Grants)
            {
                var maxTtl = grant.Source == TemporaryAppearanceSourceKind.Frostbrand ? 45_000
                    : descriptor.Sources.FirstOrDefault(source => source.Kind == grant.Source)?.ClaimTtlMs ?? 0;
                var remaining = Math.Clamp(grant.RemainingMs, 0, Math.Max(0, maxTtl));
                if (remaining > 0) _leaseDeadlines[(peer.User.UID, grant.Source)] = now + remaining;
            }
        }
        var hadTemporaryOnlyPeer = HasTemporaryOnlyPeer();
        _pairs.ReconcileTemporaryAppearance(localSnapshot);
        if (!hadTemporaryOnlyPeer && HasTemporaryOnlyPeer())
            _chatGui.Print(TemporarySyncEnabledMessage);
    }

    private bool HasTemporaryOnlyPeer()
        => _pairs.GetTemporaryAppearancePairs().Any(pair => !pair.HasDurableConnection
            && pair.TemporaryAppearance!.Grants.Any(grant => grant.Source != TemporaryAppearanceSourceKind.Frostbrand));

    private void ExpireLocalLeases()
    {
        var now = Environment.TickCount64;
        lock (_leaseLock)
        {
            if (!_leaseDeadlines.Values.Any(deadline => deadline <= now)) return;
            foreach (var key in _leaseDeadlines.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray())
                _leaseDeadlines.Remove(key);
        }

        ReconcileLiveGrants();
        Interlocked.Exchange(ref _snapshotRefreshPending, 1);
        TryQueueSnapshotRefresh();
    }

    private void ReconcileLiveGrants()
    {
        var peers = _pairs.GetTemporaryAppearancePairs().Select(pair => new TemporaryAppearancePeer
        {
            User = pair.UserData,
            CharacterIdent = pair.Ident,
            Grants = pair.TemporaryAppearance!.Grants.Where(grant => GetRemainingLeaseMs(pair.UserData.UID, grant.Source) > 0)
                .ToList(),
        }).Where(peer => peer.Grants.Count > 0).ToList();
        _pairs.ReconcileTemporaryAppearance(new TemporaryAppearanceSnapshot { Peers = peers });
    }

    private void SuspendAllSources(TemporaryAppearanceOperation operation, string operationName)
    {
        var now = DateTimeOffset.UtcNow;
        var active = _sources
            .Where(entry => entry.Value.ClaimEnabled && entry.Value.CanAttempt(now))
            .Select(entry => entry.Key)
            .ToArray();
        SuspendLocalSources();
        var descriptor = _descriptor;
        if (descriptor == null || !_api.IsConnected || active.Length == 0) return;
        QueueNetworkOperation(async () =>
        {
            foreach (var sourceKind in active)
                await SendOperationAsync(descriptor, sourceKind, operation, null).ConfigureAwait(false);
        }, operationName);
    }

    private void SuspendLocalSources()
    {
        foreach (var state in _sources.Values)
        {
            state.CandidateRoster = string.Empty;
            state.AcceptedRoster = string.Empty;
            state.StableSamples = 0;
            state.LocalRosterAvailable = false;
        }
        lock (_leaseLock)
        {
            var rosterKeys = _leaseDeadlines.Keys.Where(key => key.Source != TemporaryAppearanceSourceKind.Frostbrand).ToArray();
            if (rosterKeys.Length == 0) return;
            foreach (var key in rosterKeys) _leaseDeadlines.Remove(key);
        }
        ReconcileLiveGrants();
    }

    private void TryQueueSnapshotRefresh()
    {
        if (Volatile.Read(ref _snapshotRefreshPending) == 0) return;
        if (QueueNetworkOperation(RefreshSnapshotAsync, nameof(RefreshSnapshotAsync)))
            Interlocked.Exchange(ref _snapshotRefreshPending, 0);
    }

    private bool QueueNetworkOperation(Func<Task> operation, string name)
    {
        if (Interlocked.CompareExchange(ref _networkInFlight, 1, 0) != 0) return false;
        _ = _backgroundTasks.Run(async () =>
        {
            try
            {
                await _networkGate.WaitAsync().ConfigureAwait(false);
                try { await operation().ConfigureAwait(false); }
                finally { _networkGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Logger.LogWarning(ex, "Temporary appearance operation {Operation} failed", name); }
            finally
            {
                Interlocked.Exchange(ref _networkInFlight, 0);
                TryQueueSnapshotRefresh();
            }
        }, name);
        return true;
    }

    internal string? CaptureFrostbrandRosterDigest()
    {
        if (_descriptor is not { } descriptor || !_rosterReader.TryCapture(out var roster)) return null;
        var source = descriptor.Sources.SingleOrDefault(item => item.Kind == roster.Source);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var epoch = source?.ClaimEpochs.SingleOrDefault(item => item.ValidFromUnixMs <= now && item.ValidUntilUnixMs > now);
        if (source == null || epoch == null || roster.ContentIds.Length > source.MaxMembers) return null;
        return Convert.ToHexString(BuildObservation(roster, epoch).RosterDigest);
    }

    private static CompleteRosterObservation BuildObservation(TemporaryRosterCapture roster, TemporaryAppearanceClaimEpoch epoch)
    {
        var tokens = roster.ContentIds.Select(contentId => ComputeToken(epoch, roster.Source,
                CharacterIdentityProtocol.FromContentId(contentId)))
            .OrderBy(Convert.ToHexString, StringComparer.Ordinal).ToList();
        return new CompleteRosterObservation
        {
            ClaimEpochId = epoch.EpochId,
            Layout = roster.Layout,
            DeclaredMemberCount = tokens.Count,
            MemberTokens = tokens,
            RosterDigest = TemporaryAppearanceClaimProtocol.ComputeRosterDigest(epoch.ServerScope, epoch.EpochId,
                roster.Source, roster.Layout, tokens),
        };
    }

    private static byte[] ComputeToken(TemporaryAppearanceClaimEpoch epoch,
        TemporaryAppearanceSourceKind source, string ident)
        => TemporaryAppearanceClaimProtocol.ComputeMemberToken(epoch.KeyMaterial, epoch.ServerScope,
            epoch.EpochId, source, ident);

    private sealed class SourceState
    {
        public string CandidateRoster { get; set; } = string.Empty;
        public string AcceptedRoster { get; set; } = string.Empty;
        public int StableSamples { get; set; }
        public bool ClaimEnabled { get; set; }
        public bool LocalRosterAvailable { get; set; }
        public ulong Generation { get; set; }
        public ulong Sequence { get; set; }
        public DateTimeOffset RefreshAtUtc { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset RetryAtUtc { get; private set; } = DateTimeOffset.MinValue;
        private int ConsecutiveFailures { get; set; }

        public bool CanAttempt(DateTimeOffset now) => now >= RetryAtUtc;

        public void ScheduleServerRetry(TimeSpan delay)
        {
            ConsecutiveFailures = 0;
            RetryAtUtc = DateTimeOffset.UtcNow.Add(ClampRetryDelay(delay));
        }

        public void ScheduleFailureRetry(TimeSpan minimumDelay)
        {
            ConsecutiveFailures = Math.Min(ConsecutiveFailures + 1, 16);
            var exponentialSeconds = 1 << Math.Min(ConsecutiveFailures - 1, 8);
            var delay = TimeSpan.FromSeconds(exponentialSeconds);
            if (delay < minimumDelay) delay = minimumDelay;
            RetryAtUtc = DateTimeOffset.UtcNow.Add(ClampRetryDelay(delay));
        }

        public void ResetRetry()
        {
            ConsecutiveFailures = 0;
            RetryAtUtc = DateTimeOffset.MinValue;
        }

        private static TimeSpan ClampRetryDelay(TimeSpan delay)
        {
            if (delay < MinimumRetryDelay) return MinimumRetryDelay;
            return delay > MaximumRetryDelay ? MaximumRetryDelay : delay;
        }

        public void Reset()
        {
            CandidateRoster = string.Empty;
            AcceptedRoster = string.Empty;
            StableSamples = 0;
            ClaimEnabled = false;
            LocalRosterAvailable = false;
            Generation = 0;
            Sequence = 0;
            RefreshAtUtc = DateTimeOffset.MinValue;
            ResetRetry();
        }
    }
}
