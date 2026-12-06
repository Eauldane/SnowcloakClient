using Microsoft.Extensions.Logging;
using Snowcloak.API.Data;
using Snowcloak.API.Dto.CharaData;
using Snowcloak.API.Dto.User;
using Snowcloak.WebAPI;

namespace Snowcloak.Services.Pairing;

internal sealed class AvailabilitySubscriptionClient : IDisposable
{
    private const int MaxSubscriptionSnapshot = 256;
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);
    private static readonly Action<ILogger, int, int, Exception?> LogSnapshotTrimmed =
        LoggerMessage.Define<int, int>(LogLevel.Warning, new EventId(1, nameof(LogSnapshotTrimmed)),
            "Nearby ident snapshot exceeds server cap; trimming to {MaxCount} entries (had {Count})");
    private static readonly Action<ILogger, Exception?> LogSubscriptionUpdateFailed =
        LoggerMessage.Define(LogLevel.Trace, new EventId(2, nameof(LogSubscriptionUpdateFailed)),
            "Failed to update pairing availability subscription");
    private static readonly Action<ILogger, Exception?> LogUnsubscribeFailed =
        LoggerMessage.Define(LogLevel.Trace, new EventId(3, nameof(LogUnsubscribeFailed)),
            "Failed to unsubscribe from pairing availability push channel");

    private readonly ILogger _logger;
    private readonly Lazy<ApiController> _apiController;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();
    private PairingAvailabilitySubscriptionState _state = PairingAvailabilitySubscriptionState.Idle;
    private bool _pushChannelAvailable;
    private LocationInfo? _lastLocation;
    private readonly TimeProvider _timeProvider;
    private HashSet<string> _acknowledgedNearby = new(StringComparer.Ordinal);
    private HashSet<string> _acknowledgedProximity = new(StringComparer.Ordinal);
    private long _lastAcknowledgedTimestamp;
    private int _generation;

    public AvailabilitySubscriptionClient(ILogger logger, Lazy<ApiController> apiController, TimeProvider? timeProvider = null)
    {
        _logger = logger;
        _apiController = apiController;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsChannelActive
    {
        get
        {
            lock (_stateLock)
            {
                return _state == PairingAvailabilitySubscriptionState.Active && _pushChannelAvailable;
            }
        }
    }

    public bool PushChannelAvailable
    {
        get
        {
            lock (_stateLock)
            {
                return _pushChannelAvailable;
            }
        }
    }

    public void ResetConnection()
    {
        lock (_stateLock)
        {
            _generation++;
            _acknowledgedNearby = new(StringComparer.Ordinal);
            _acknowledgedProximity = new(StringComparer.Ordinal);
            _state = PairingAvailabilitySubscriptionState.Idle;
            _pushChannelAvailable = false;
            _lastLocation = null;
        }
    }

    public void ResetLocation() => ResetConnection();

    public async Task<bool> UpdateAsync(LocationInfo location,
        IReadOnlyCollection<string> nearbySnapshot, IReadOnlyCollection<string> proximitySnapshot,
        bool force = false, bool forceFullSnapshot = false,
        CancellationToken cancellationToken = default)
    {
        if (force)
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        else if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return PushChannelAvailable;

        int generation;
        lock (_stateLock) generation = _generation;
        try
        {
            if (!_apiController.Value.IsConnected && (!force || !await WaitForApiConnectionAsync(cancellationToken).ConfigureAwait(false)))
            {
                MarkUpdateFailed(generation);
                return false;
            }

            var nearby = NormalizeSnapshot(nearbySnapshot);
            var proximity = NormalizeSnapshot(proximitySnapshot);
            bool replace;
            string[] added;
            string[] removed;
            bool sendProximity;
            lock (_stateLock)
            {
                if (generation != _generation)
                    return false;
                replace = force || forceFullSnapshot || _state != PairingAvailabilitySubscriptionState.Active
                    || !_lastLocation.HasValue || _lastLocation.Value.ServerId != location.ServerId
                    || _lastLocation.Value.TerritoryId != location.TerritoryId;
                added = nearby.Except(_acknowledgedNearby, StringComparer.Ordinal).ToArray();
                removed = _acknowledgedNearby.Except(nearby, StringComparer.Ordinal).ToArray();
                sendProximity = replace || !_acknowledgedProximity.SetEquals(proximity);
                if (!replace && added.Length == 0 && removed.Length == 0 && !sendProximity
                    && _timeProvider.GetElapsedTime(_lastAcknowledgedTimestamp) < HeartbeatInterval)
                    return true;
                if (replace)
                {
                    _state = forceFullSnapshot ? PairingAvailabilitySubscriptionState.Resuming : PairingAvailabilitySubscriptionState.Subscribing;
                    _pushChannelAvailable = false;
                }
            }

            var subscription = new PairingAvailabilitySubscriptionDto(location.ServerId, location.TerritoryId,
                replace ? nearby : Array.Empty<string>(), replace ? Array.Empty<string>() : added,
                replace ? Array.Empty<string>() : removed)
            {
                ProximityIdents = sendProximity ? proximity : null,
                ReplaceSnapshot = replace,
            };
            cancellationToken.ThrowIfCancellationRequested();
            var sentAt = _timeProvider.GetTimestamp();
            var subscribed = await _apiController.Value.UserSubscribePairingAvailability(subscription).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_stateLock)
            {
                if (generation != _generation)
                    return false;
                _state = subscribed ? PairingAvailabilitySubscriptionState.Active : PairingAvailabilitySubscriptionState.Idle;
                _pushChannelAvailable = subscribed;
                if (subscribed)
                {
                    _lastLocation = location;
                    _acknowledgedNearby = nearby;
                    _acknowledgedProximity = proximity;
                    _lastAcknowledgedTimestamp = sentAt;
                }
            }
            return subscribed;
        }
        catch (OperationCanceledException)
        {
            MarkUpdateFailed(generation);
            throw;
        }
        catch (Exception ex)
        {
            LogSubscriptionUpdateFailed(_logger, ex);
            MarkUpdateFailed(generation);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private HashSet<string> NormalizeSnapshot(IReadOnlyCollection<string> snapshot)
    {
        var normalized = snapshot.Where(ident => !string.IsNullOrWhiteSpace(ident))
            .ToHashSet(StringComparer.Ordinal);
        if (normalized.Count <= MaxSubscriptionSnapshot)
            return normalized;
        LogSnapshotTrimmed(_logger, MaxSubscriptionSnapshot, normalized.Count, null);
        return normalized.Order(StringComparer.Ordinal).Take(MaxSubscriptionSnapshot).ToHashSet(StringComparer.Ordinal);
    }

    private void MarkUpdateFailed(int generation)
    {
        lock (_stateLock)
        {
            if (generation != _generation)
                return;
            _state = PairingAvailabilitySubscriptionState.Idle;
            _pushChannelAvailable = false;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        ResetConnection();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_apiController.IsValueCreated && _apiController.Value.IsConnected)
                await _apiController.Value.UserUnsubscribePairingAvailability().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogUnsubscribeFailed(_logger, ex);
        }
        finally
        {
            ResetConnection();
            _gate.Release();
        }
    }

    private async Task<bool> WaitForApiConnectionAsync(CancellationToken cancellationToken)
    {
        const int retryCount = 10;
        const int retryDelayMs = 200;

        for (var attempt = 0; attempt < retryCount; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);

            if (_apiController.Value.IsConnected)
                return true;
        }

        return _apiController.Value.IsConnected;
    }

    public void Dispose() => _gate.Dispose();
}

internal enum PairingAvailabilitySubscriptionState
{
    Idle,
    Subscribing,
    Active,
    Resuming,
}
