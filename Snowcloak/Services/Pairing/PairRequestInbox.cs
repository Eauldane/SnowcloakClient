using System.Collections.Concurrent;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.Logging;
using Snowcloak.API.Dto.User;
using Snowcloak.API.Dto.TemporaryAppearance;
using Snowcloak.Services.Mediator;
using Snowcloak.Utils;
using Snowcloak.WebAPI;

namespace Snowcloak.Services.Pairing;

internal sealed class PairRequestInbox
{
    private readonly ILogger _logger;
    private readonly BackgroundTaskTracker _backgroundTasks;
    private readonly Lazy<ApiController> _apiController;
    private readonly SnowMediator _mediator;
    private readonly IToastGui _toastGui;
    private readonly IChatGui _chatGui;
    private readonly Func<PairingRequestDto, bool, RequesterDisplay> _displayResolver;
    private readonly Func<string, bool> _cacheRequesterSnapshot;
    private readonly Action<PairingRequestDto, string> _applyAutoNote;
    private readonly ConcurrentDictionary<Guid, byte> _responding = new();
    private readonly ConcurrentDictionary<Guid, PairingRequestDto> _pendingRequests = new();

    public PairRequestInbox(ILogger logger, BackgroundTaskTracker backgroundTasks,
        Lazy<ApiController> apiController, SnowMediator mediator, IToastGui toastGui, IChatGui chatGui,
        Func<PairingRequestDto, bool, RequesterDisplay> displayResolver,
        Func<string, bool> cacheRequesterSnapshot,
        Action<PairingRequestDto, string> applyAutoNote)
    {
        _logger = logger;
        _backgroundTasks = backgroundTasks;
        _apiController = apiController;
        _mediator = mediator;
        _toastGui = toastGui;
        _chatGui = chatGui;
        _displayResolver = displayResolver;
        _cacheRequesterSnapshot = cacheRequesterSnapshot;
        _applyAutoNote = applyAutoNote;
    }

    public IReadOnlyCollection<PairingRequestDto> GetPendingRequests()
        => _pendingRequests.Values.ToList();

    public void Receive(PairingRequestDto dto)
    {
        _ = _backgroundTasks.Run(() => HandleRequestAsync(dto), nameof(HandleRequestAsync));
    }

    public void Clear()
    {
        if (_pendingRequests.IsEmpty)
            return;

        _pendingRequests.Clear();
        _mediator.Publish(new PairingRequestListChangedMessage());
    }

    public async Task RespondAsync(PairingRequestDto request, bool accepted, string? reason = null, TemporaryPairDuration? duration = null)
    {
        if (!_responding.TryAdd(request.RequestId, 0)) return;
        try
        {
            var note = _displayResolver(request, false).Name;
            var result = await RespondWithDecisionAsync(request.RequestId, accepted, reason, duration).ConfigureAwait(false);
            if (result == PairingDecisionResult.Undelivered)
            {
                if (!duration.HasValue) _toastGui.ShowNormal("Pairing response not delivered. Retry the request.");
                return;
            }
            if (result == PairingDecisionResult.Expired)
                _toastGui.ShowNormal("Pairing request expired.");

            if (result == PairingDecisionResult.Accepted && !string.IsNullOrWhiteSpace(note))
                _applyAutoNote(request, note);

            _pendingRequests.TryRemove(request.RequestId, out _);
            _mediator.Publish(new PairingRequestListChangedMessage());
        }
        finally { _responding.TryRemove(request.RequestId, out _); }
    }

    public Task RespondAsync(Guid requestId, bool accepted, string? reason = null, TemporaryPairDuration? duration = null)
    {
        if (_pendingRequests.TryGetValue(requestId, out var request))
            return RespondAsync(request, accepted, reason, duration);

        return RespondWithDecisionAsync(requestId, accepted, reason, duration);
    }

    public void Remove(Guid requestId)
    {
        if (_pendingRequests.TryRemove(requestId, out _))
            _mediator.Publish(new PairingRequestListChangedMessage());
    }

    private async Task HandleRequestAsync(PairingRequestDto dto)
    {
        if (IsMalformed(dto))
        {
            _logger.LogWarning("Rejecting malformed pair request: missing requester ident and UID (RequestId: {RequestId})", dto.RequestId);
            await RespondAsync(dto.RequestId, false, "Malformed pairing request. Try moving a little closer?").ConfigureAwait(false);
            return;
        }

        if (!_pendingRequests.TryAdd(dto.RequestId, dto)) return;
        _cacheRequesterSnapshot(dto.RequesterIdent);
        _mediator.Publish(new PairingRequestReceivedMessage(dto));
        _mediator.Publish(new PairingRequestListChangedMessage());
        var requesterName = _displayResolver(dto, false).Name ?? dto.Requester?.AliasOrUID ?? "Unknown character";
        _toastGui.ShowQuest(requesterName + " sent a pairing request.");
        _chatGui.Print($"[Snowcloak] {requesterName} sent a pairing request.");
    }

    private async Task<PairingDecisionResult> RespondWithDecisionAsync(Guid requestId, bool accepted, string? reason, TemporaryPairDuration? duration)
    {
        try
        {
            if (accepted && duration.HasValue)
                return await _apiController.Value.UserAcceptTemporaryPair(requestId, duration.Value).ConfigureAwait(false);
            return await _apiController.Value
                .UserDecidePairRequest(new PairingRequestDecisionDto(requestId, accepted, reason))
                .ConfigureAwait(false);
        }
        catch (Microsoft.AspNetCore.SignalR.HubException) when (duration.HasValue)
        {
            _toastGui.ShowNormal("Temporary pairing unavailable. Check that both players are online with Frostbrand enabled.");
            return PairingDecisionResult.Undelivered;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to respond to request {RequestId}", requestId);
            if (duration.HasValue) _toastGui.ShowNormal("Temporary pairing response not delivered. Try again.");
            return PairingDecisionResult.Undelivered;
        }
    }

    private static bool IsMalformed(PairingRequestDto dto)
    {
        var uid = dto.Requester?.UID;
        return string.IsNullOrWhiteSpace(dto.RequesterIdent) && string.IsNullOrWhiteSpace(uid);
    }

}
