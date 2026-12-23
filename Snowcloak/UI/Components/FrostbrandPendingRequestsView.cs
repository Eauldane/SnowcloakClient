using Dalamud.Bindings.ImGui;
using ElezenTools.UI.Mvu;
using ElezenTools.UI;
using Dalamud.Interface;
using Snowcloak.Services.Pairing;

namespace Snowcloak.UI.Components;

public static class FrostbrandPendingRequestsView
{
    public static void Draw(AvailabilityViewState state, IDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(dispatcher);

        ModernSection.Header(FontAwesomeIcon.Inbox, "Incoming requests");
        if (state.PendingRequestCount == 0)
        {
            ImGui.TextDisabled("No pending requests.");
            return;
        }

        using (Dalamud.Interface.Utility.Raii.ImRaii.Disabled(!state.PairingEnabled))
            PendingPairRequestSection.Draw(state.PendingRequests, dispatcher);
    }
}
