using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using ElezenTools.UI;
using ElezenTools.UI.Mvu;
using Snowcloak.Services.Pairing;
using Snowcloak.UI.PairingAvailability;
using System.Security.Cryptography;

namespace Snowcloak.UI.Components;

public sealed class FrostbrandEnableFlow
{
    private bool _modalShown;
    private bool _useUriangerText;

    public void Draw(AvailabilityViewState state, IDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(dispatcher);

        var pairingEnabled = state.PairingEnabled;
        var requestedPairingEnabled = pairingEnabled;
        if (ImGui.Checkbox("Enable Frostbrand", ref requestedPairingEnabled))
        {
            if (requestedPairingEnabled && !pairingEnabled)
            {
                _useUriangerText = RandomNumberGenerator.GetInt32(99) == 0;
                _modalShown = true;
                ImGui.OpenPopup("Enable Frostbrand pairing?");
            }
            else
            {
                dispatcher.Dispatch(new SetPairingEnabledIntent(requestedPairingEnabled));
            }
        }

        ElezenImgui.DrawHelpText("Disable to hide pairing highlights, suppress right-click pairing actions, and stop receiving new pair requests.");
        DrawModal(dispatcher);
    }

    private void DrawModal(IDispatcher dispatcher)
    {
        if (!ImGui.BeginPopupModal("Enable Frostbrand pairing?", ref _modalShown, SnowcloakUi.PopupWindowFlags))
            return;

        DrawConsent(dispatcher);

        ElezenImgui.SetScaledWindowSize(500);
        ImGui.EndPopup();
    }

    private void DrawConsent(IDispatcher dispatcher)
    {
        if (_useUriangerText)
        {
            ElezenImgui.WrappedText("Frostbrand be a covenant of mutual accord, whereby those who do willingly partake therein may perceive, among the souls nearby, others likewise disposed unto pairing.");
            ElezenImgui.WrappedText("Know also that though Snowcloak doth grant thee wards and strictures, by which thou mayest deny communion with those thou wouldst not suffer, yet whilst Frostbrand remaineth enabled, any who behold thee through its sight shall discern that thou makest use of Snowcloak.");
            ElezenImgui.WrappedText("Ponder well, then, the peril to thine own privacy that this revelation entailest. Shouldst thou resolve to walk this path regardless, thou art strongly counseled to set thy filters with all haste - best done where few eyes linger and fewer ears attend.");
        }
        else
        {
            ElezenImgui.WrappedText(
                "Frostbrand is a system that, when opted-in to, shows other nearby users who've opted in that you're open to pairing.");
            ElezenImgui.WrappedText(
                "Whilst Snowcloak provides filters to limit who can find you, please be aware that anyone who can see you through Frostbrand will know that you're using Snowcloak.");
            ElezenImgui.WrappedText(
                "Please take the time to understand the privacy risk this introduces, and if you choose to enable the system, you're advised to configure filters immediately, preferably in a quiet area.");
        }

        ElezenImgui.WrappedText("Snowcloak sends your level, home world, race, clan, game gender, interests, filters, adult profile setting and a rotating party or alliance hash to the server for matching.");
        ElezenImgui.WrappedText(_useUriangerText ? "Wilt thou press on?" : "Continue?");
        FrostbrandPanelChrome.DrawSoftSeparator();
        ImGuiHelpers.ScaledDummy(new Vector2(0, 2));

        var size = new Vector2(GetConsentButtonWidth(), 0);
        if (ImGui.Button(_useUriangerText ? "Thus do I assent" : "Confirm", size))
            Confirm(dispatcher);
        ImGui.SameLine();
        if (ImGui.Button(_useUriangerText ? "I shall refrain##cancelFrostbrandEnable" : "Cancel##cancelFrostbrandEnable", size))
            Cancel();
    }

    private static float GetConsentButtonWidth()
        => (ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X -
            ImGui.GetStyle().ItemSpacing.X) / 2;

    private void Confirm(IDispatcher dispatcher)
    {
        dispatcher.Dispatch(new SetPairingEnabledIntent(true));
        _modalShown = false;
        ImGui.CloseCurrentPopup();
    }

    private void Cancel()
    {
        _modalShown = false;
        ImGui.CloseCurrentPopup();
    }
}
