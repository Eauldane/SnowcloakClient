using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Microsoft.Extensions.Logging;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;
using Snowcloak.Services.Pairing;
using Snowcloak.UI.PairingAvailability;
using Snowcloak.UI.Components;
using System;
using System.Numerics;

namespace Snowcloak.UI;


public sealed class PairingAvailabilityWindow : WindowMediatorSubscriberBase, IStaticWindow
{
    private readonly AvailabilityDispatcher _dispatcher;
    private readonly PairingAvailabilityStore _store;
    private readonly PairingAvailabilityView _view;
    private readonly TitleBarButton _lockButton;
    private bool _locked;

    public PairingAvailabilityWindow(ILogger<PairingAvailabilityWindow> logger, SnowMediator mediator,
        PairRequestService pairRequestService, DalamudUtilService dalamudUtilService,
        BbCodeRenderService bbCodeRenderService,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Frostbrand - Open to Pairs###SnowcloakPairingAvailability", performanceCollectorService)
    {
        ArgumentNullException.ThrowIfNull(pairRequestService);

        _store = pairRequestService.AvailabilityStore;
        _dispatcher = new AvailabilityDispatcher(logger, pairRequestService, dalamudUtilService, mediator);
        _view = new PairingAvailabilityView(bbCodeRenderService);

        SetScaledSizeConstraints(new Vector2(350, 200));

        RespectCloseHotkey = true;

        TitleBarButtons.Add(new TitleBarButton()
        {
            ShowTooltip = () => ImGui.SetTooltip("Refresh list of nearby players"),
            Click = _ => _dispatcher.Dispatch(new RefreshAvailabilityIntent()),
            Icon = FontAwesomeIcon.SyncAlt
        });

        _lockButton = new TitleBarButton()
        {
            ShowTooltip = () => ImGui.SetTooltip(_locked ? "Unlock to resume live updates" : "Lock list to pause updates"),
            Click = _ => _dispatcher.Dispatch(new SetLockedIntent(!_locked)),
            Icon = FontAwesomeIcon.LockOpen
        };
        TitleBarButtons.Add(_lockButton);
        SyncLockButton(_store.State.Locked);
        _store.RefreshState();
    }

    protected override void DrawInternal()
    {
        var state = _store.State;
        SyncLockButton(state.Locked);
        _view.Draw(state, _dispatcher);
    }

    private void SyncLockButton(bool locked)
    {
        _locked = locked;
        _lockButton.Icon = locked ? FontAwesomeIcon.Lock : FontAwesomeIcon.LockOpen;
    }

}
