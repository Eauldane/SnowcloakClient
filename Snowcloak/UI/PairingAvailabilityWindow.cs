using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Microsoft.Extensions.Logging;
using Snowcloak.Configuration;
using Snowcloak.Services;
using Snowcloak.Services.Mediator;
using Snowcloak.Services.Pairing;
using Snowcloak.UI.PairingAvailability;
using Snowcloak.UI.Components;
using Snowcloak.WebAPI;
using System;
using System.Numerics;

namespace Snowcloak.UI;


public sealed class PairingAvailabilityWindow : WindowMediatorSubscriberBase, IStaticWindow
{
    private readonly ApiController _api;
    private readonly AvailabilityDispatcher _dispatcher;
    private readonly PairingAvailabilityStore _store;
    private readonly FrostbrandPanel _panel;
    private readonly TitleBarButton _lockButton;
    private bool _locked;

    public PairingAvailabilityWindow(ILogger<PairingAvailabilityWindow> logger, SnowMediator mediator,
        ApiController api, PairRequestService pairRequestService, DalamudUtilService dalamudUtilService,
        SnowcloakConfigService configService, PairingFilterConfigService filterConfigService,
        PairDisplayDecorationService guiHookService, BbCodeRenderService bbCodeRenderService,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Frostbrand - Open to Pairs###SnowcloakPairingAvailability", performanceCollectorService)
    {
        ArgumentNullException.ThrowIfNull(pairRequestService);

        _api = api;
        _store = pairRequestService.AvailabilityStore;
        _dispatcher = new AvailabilityDispatcher(logger, pairRequestService, dalamudUtilService, mediator);
        _panel = new FrostbrandPanel(configService, filterConfigService, dalamudUtilService,
            guiHookService, pairRequestService, _dispatcher, bbCodeRenderService);

        Mediator.Subscribe<OpenFrostbrandUiMessage>(this, _ =>
        {
            if (IsOpen) _panel.SelectOpeningTab();
            else IsOpen = true;
            BringToFront();
        });

        Size = new Vector2(960, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SetScaledSizeConstraints(new Vector2(410, 320));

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

    public override void OnOpen() => _panel.SelectOpeningTab();

    protected override void DrawInternal()
    {
        if (!_api.IsConnected)
        {
            ImGui.TextDisabled("Connect to Snowcloak to use Frostbrand.");
            return;
        }

        var state = _store.State;
        SyncLockButton(state.Locked);
        _panel.Draw(state);
    }

    private void SyncLockButton(bool locked)
    {
        _locked = locked;
        _lockButton.Icon = locked ? FontAwesomeIcon.Lock : FontAwesomeIcon.LockOpen;
    }

}
