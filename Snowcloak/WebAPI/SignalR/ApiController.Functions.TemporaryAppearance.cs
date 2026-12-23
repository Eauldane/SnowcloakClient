using Microsoft.AspNetCore.SignalR.Client;
using Snowcloak.API.Dto.TemporaryAppearance;
using Snowcloak.API.Protocol;
using Snowcloak.Services.Mediator;

namespace Snowcloak.WebAPI;

public partial class ApiController
{
    private object? _renewedDescriptorConnection;
    private TemporaryAppearanceDescriptor? _renewedDescriptor;

    public async Task<TemporaryAppearanceDescriptor> TemporaryAppearanceRenew()
    {
        var connection = _connectionContext.Dto;
        var descriptor = await _snowHub!.InvokeAsync<TemporaryAppearanceDescriptor>(nameof(TemporaryAppearanceRenew), _connectionLifecycle.ConnectionToken).ConfigureAwait(false);
        if (!ReferenceEquals(connection, _connectionContext.Dto)) throw new OperationCanceledException("The connection changed during renewal.");
        _renewedDescriptor = descriptor;
        _renewedDescriptorConnection = connection;
        return descriptor;
    }

    public TemporaryAppearanceDescriptor? TemporaryAppearanceDescriptor
        => ReferenceEquals(_renewedDescriptorConnection, _connectionContext.Dto) && _renewedDescriptor != null
            ? _renewedDescriptor : _connectionContext.Dto?.TemporaryAppearance;

    public bool SupportsTemporaryAppearance => IsConnected
        && TemporaryAppearanceDescriptor is not null;

    public async Task<TemporaryAppearanceCommandResult> TemporaryAppearanceUpdate(TemporaryAppearanceSourceCommand command)
        => await _snowHub!.InvokeAsync<TemporaryAppearanceCommandResult>(nameof(TemporaryAppearanceUpdate), command,
            _connectionLifecycle.ConnectionToken).ConfigureAwait(false);

    public async Task<TemporaryAppearanceSnapshot> TemporaryAppearanceGetSnapshot(TemporaryAppearanceSnapshotRequest request)
        => await _snowHub!.InvokeAsync<TemporaryAppearanceSnapshot>(nameof(TemporaryAppearanceGetSnapshot), request,
            _connectionLifecycle.ConnectionToken).ConfigureAwait(false);

    public async Task<TemporaryAppearanceSnapshot> TemporaryAppearanceSetPeerConsent(TemporaryAppearancePeerConsentCommand command)
        => await _snowHub!.InvokeAsync<TemporaryAppearanceSnapshot>(nameof(TemporaryAppearanceSetPeerConsent), command,
            _connectionLifecycle.ConnectionToken).ConfigureAwait(false);

    public Task<Snowcloak.API.Dto.User.PairingDecisionResult> UserAcceptTemporaryPair(Guid requestId, TemporaryPairDuration duration)
    {
        CheckConnection();
        return _snowHub!.InvokeAsync<Snowcloak.API.Dto.User.PairingDecisionResult>(nameof(UserAcceptTemporaryPair),
            requestId, duration, _connectionLifecycle.ConnectionToken);
    }

    public Task<TemporaryAppearanceSnapshot> UserStopTemporaryPair(Guid pairId)
        => _snowHub!.InvokeAsync<TemporaryAppearanceSnapshot>(nameof(UserStopTemporaryPair), pairId, _connectionLifecycle.ConnectionToken);

    public Task Client_TemporaryAppearanceInvalidated(TemporaryAppearanceInvalidated invalidation)
    {
        var descriptor = TemporaryAppearanceDescriptor;
        if (descriptor == null
            || !invalidation.ServerEpoch.AsSpan().SequenceEqual(descriptor.ServerEpoch)
            || !invalidation.BindingId.AsSpan().SequenceEqual(descriptor.BindingId))
            return Task.CompletedTask;
        ExecuteSafely(() => Mediator.Publish(new TemporaryAppearanceInvalidatedMessage(invalidation)));
        return Task.CompletedTask;
    }
}
