using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;
using System.Threading.Tasks;
using Snowcloak.Services;
using Snowcloak.Configuration;
using Snowcloak.Services.Venue;
using Snowcloak.API.Data.Enum;
using Snowcloak.API.Data.Extensions;
using Dalamud.Utility;
using ElezenTools.UI;
using Snowcloak.Utils;
using ElezenTools.Housing;
using System.Globalization;
using System.Text;

namespace Snowcloak.UI.Components.Popup;

internal sealed class VenueSyncshellPopupHandler : IPopupHandler
{
    private readonly BbCodeRenderService _bbCodeRenderService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly UiFontService _fontService;
    private readonly VenueSyncshellService _venueSyncshellService;
    private readonly SnowcloakConfigService _configService;
    private bool _closeOnSuccess;
    private bool _disableAnimationsOnJoin;
    private bool _disableSoundsOnJoin;
    private bool _disableVfxOnJoin;
    private bool _isJoining;
    private bool _joinFailed;
    private VenueSyncshellPrompt? _prompt;

    public VenueSyncshellPopupHandler(UiFontService fontService, BbCodeRenderService bbCodeRenderService,
        DalamudUtilService dalamudUtilService, VenueSyncshellService venueSyncshellService, SnowcloakConfigService configService)
    {
        _fontService = fontService;
        _bbCodeRenderService = bbCodeRenderService;
        _dalamudUtilService = dalamudUtilService;
        _venueSyncshellService = venueSyncshellService;
        _configService = configService;
    }

    public Vector2 PopupSize => new(550, 450);
    public bool ShowClose => false;

    public void DrawContent()
    {
        if (_prompt == null) return;
        if (!_venueSyncshellService.IsPromptCurrent(_prompt.PromptId))
        {
            ImGui.CloseCurrentPopup();
            return;
        }
        if (!SyncshellFirstUseWarning.Draw(_configService)) return;

        if (_closeOnSuccess)
        {
            ImGui.CloseCurrentPopup();
            _closeOnSuccess = false;
        }

        var venue = _prompt.Venue;

        using (_fontService.UidFont.Push())
            ElezenImgui.ColouredText(venue.VenueName, ElezenTools.UI.Colour.HexToVector4(venue.JoinInfo.Group.DisplayColour));

        ImGuiHelpers.ScaledDummy(5f);

        if (ImGui.BeginTable("venue_info_table", 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.PadOuterX))
        {
            AddInfoRow(FontAwesomeIcon.MapMarkedAlt, "Venue location", GetHousingPlotName(_prompt.Location));
            AddInfoRow(FontAwesomeIcon.User, "Host", venue.VenueHost);
            AddInfoRow(FontAwesomeIcon.Globe, "Website", venue.VenueWebsite, isLink: true);
            ImGui.EndTable();        
        }

        if (!string.IsNullOrWhiteSpace(venue.VenueDescription))
        {
            ImGuiHelpers.ScaledDummy(8f);
            ElezenImgui.WrappedText("About this venue");
            using var child = ImRaii.Child("##venue_description",
                new Vector2(-1, MathF.Max(100f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing() * 3.75f)),
                true,
                ImGuiWindowFlags.AlwaysVerticalScrollbar);
            if (child)
            {
                _bbCodeRenderService.Render(venue.VenueDescription, ImGui.GetContentRegionAvail().X);
                
            }
        }
        ElezenImgui.WrappedText("This housing plot has a venue registered to it, and you have venue auto-joins enabled in settings.");
        ElezenImgui.WrappedText("After leaving the plot, you will leave the syncshell after 90 minutes. Snowcloak staff are not responsible for the content of this venue.");

        ImGuiHelpers.ScaledDummy(8f);
        ElezenImgui.WrappedText("Initial sync permissions");
        ImGui.Checkbox("Mute sounds from this shell", ref _disableSoundsOnJoin);
        ImGui.Checkbox("Disable animations from this shell", ref _disableAnimationsOnJoin);
        ImGui.Checkbox("Disable VFX from this shell", ref _disableVfxOnJoin);

        if (_joinFailed)
        {
            ElezenImgui.ColouredWrappedText("Failed to join syncshell. Please try again.", ImGuiColors.DalamudRed);
        }

        using (ImRaii.Disabled(_isJoining))
        {
            if (ElezenImgui.ShowIconButton(FontAwesomeIcon.SignInAlt, _isJoining ? "Joining..." : "Join syncshell"))
            {
                _joinFailed = false;
                _isJoining = true;
                var promptId = _prompt.PromptId;
                var permissions = BuildInitialPermissions();
                _ = Task.Run(async () =>
                {
                    var success = await _venueSyncshellService.JoinVenueShellAsync(promptId, permissions).ConfigureAwait(false);
                    if (_prompt?.PromptId != promptId) return;
                    _joinFailed = !success;
                    _closeOnSuccess = success;
                    _isJoining = false;
                });
            }
        }
        ImGui.SameLine();
        if (ElezenImgui.ShowIconButton(FontAwesomeIcon.Times, "Close"))
        {
            ImGui.CloseCurrentPopup();
        }
    }

    public void Open(VenueSyncshellPrompt prompt)
    {
        _prompt = prompt;
        _joinFailed = false;
        _isJoining = false;
        _closeOnSuccess = false;
        _disableAnimationsOnJoin = false;
        _disableSoundsOnJoin = false;
        _disableVfxOnJoin = false;
    }

    private GroupUserPermissions BuildInitialPermissions()
    {
        var permissions = default(GroupUserPermissions);
        permissions.SetDisableSounds(_disableSoundsOnJoin);
        permissions.SetDisableAnimations(_disableAnimationsOnJoin);
        permissions.SetDisableVFX(_disableVfxOnJoin);
        return permissions;
    }
    
    
    private static void AddInfoRow(FontAwesomeIcon icon, string label, string? value, Vector4? valueColor = null, bool isLink = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return;

        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.PushFont(UiBuilder.IconFont);
        ImGui.TextUnformatted(icon.ToIconString());
        ImGui.PopFont();
        ImGui.SameLine();
        ImGui.TextColored(ImGuiColors.DalamudGrey2, label + ":");

        ImGui.TableNextColumn();
        if (valueColor.HasValue)
        {
            ImGui.TextColored(valueColor.Value, value);
        }
        else
        {
            ImGui.TextUnformatted(value);
        }

        if (isLink && ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (ImGui.IsItemClicked())
            {
                Util.OpenLink(value);
            }
        }
    }
    
    private string GetHousingPlotName(HousingPlotLocation location)
    {
        var worldName = _dalamudUtilService.WorldData.GetValueOrDefault((ushort)location.WorldId, location.WorldId.ToString(CultureInfo.InvariantCulture));
        var territoryName = _dalamudUtilService.TerritoryData.GetValueOrDefault(
            location.TerritoryId,
            string.Create(CultureInfo.InvariantCulture, $"Territory {location.TerritoryId}"));

        StringBuilder builder = new();
        builder.Append(worldName);
        builder.Append(" - ");
        builder.Append(territoryName);
        builder.Append(" - Ward ");
        builder.Append(location.WardId);
        if (location.IsApartment)
        {
            builder.Append(" Apartments");
            if (location.RoomId > 0)
            {
                builder.Append(" Room ");
                builder.Append(location.RoomId.ToString(CultureInfo.InvariantCulture));
            }
        }
        else
        {
            builder.Append(" Plot ");
            builder.Append(location.PlotId.ToString(CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }
}
