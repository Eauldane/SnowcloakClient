using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using ElezenTools.UI;
using Snowcloak.API.Dto.Group;
using Snowcloak.PlayerData.Pairs;
using Snowcloak.Services.Mediator;
using Snowcloak.WebAPI;
using System.Numerics;

namespace Snowcloak.UI.Components.Popup;

public class BanUserPopupHandler : IPopupHandler
{
    private AsyncOp _operation = new();
    private readonly ApiController _apiController;
    private string _banReason = string.Empty;
    private GroupFullInfoDto _group = null!;
    private Pair _reportedPair = null!;

    public BanUserPopupHandler(ApiController apiController)
    {
        _apiController = apiController;
    }

    public Vector2 PopupSize => new(500, 250);

    public bool ShowClose => true;

    public void DrawContent()
    {
        ElezenImgui.WrappedText(string.Format("User {0} will be banned and removed from this Syncshell.", _reportedPair.UserData.AliasOrUID));
        ImGui.InputTextWithHint("##banreason", "Ban Reason", ref _banReason, 255);

        using (ImRaii.Disabled(_operation.IsRunning || !_apiController.IsConnected))
        {
            if (ElezenImgui.ShowIconButton(FontAwesomeIcon.UserSlash, "Ban User"))
                _ = _operation.Run(() => _apiController.GroupBanUser(new GroupPairDto(_group.Group, _reportedPair.UserData), _banReason));
        }
        ElezenImgui.WrappedText("The reason will be displayed in the banlist. The current server-side alias if present (Vanity ID) will automatically be attached to the reason.");
        if (_operation.Faulted)
            ElezenImgui.ColouredWrappedText(_operation.Error ?? "Action failed.", ImGuiColors.DalamudRed);
        else if (_operation.IsCompleted)
            ImGui.CloseCurrentPopup();

    }

    public void Open(OpenBanUserPopupMessage message)
    {
        _reportedPair = message.PairToBan;
        _group = message.GroupFullInfoDto;
        _banReason = string.Empty;
        _operation = new();
    }

}
